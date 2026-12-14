using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using NasAmp.Cast.Protocol;

namespace NasAmp.Cast;

public sealed class CastConnection : IAsyncDisposable
{
    public const string SenderId = CastProtocolConstants.SenderId;
    public const string ReceiverId = CastProtocolConstants.ReceiverId;
    public const string ConnectionNamespace = CastProtocolConstants.ConnectionNamespace;
    public const string HeartbeatNamespace = CastProtocolConstants.HeartbeatNamespace;

    private readonly ICastTransport transport;
    private readonly Action<string> writeLog;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> pending = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private CancellationTokenSource? lifetime;
    private Task? reader;
    private int requestId;
    private int disposed;

    public CastConnection(ICastTransport transport, Action<string>? log = null)
    {
        this.transport = transport;
        writeLog = log ?? (_ => { });
    }

    public event Action<CastMessage>? MessageReceived;
    public event Action<Exception>? Disconnected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reader = ReadLoopAsync(lifetime.Token);
        writeLog("Cast reader started");
        await SendJsonAsync(ConnectionNamespace, ReceiverId,
            new JsonObject { ["type"] = "CONNECT" }, cancellationToken);
        writeLog("Cast CONNECT sent; channel established");
    }

    public async Task<JsonObject> RequestAsync(
        string @namespace,
        JsonObject payload,
        string? destinationId = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var id = NextRequestId();
        payload["requestId"] = id;
        var completion = new TaskCompletionSource<JsonObject>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        try
        {
            await SendJsonAsync(@namespace, destinationId ?? ReceiverId, payload, cancellationToken);
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
            using var registration = timeoutSource.Token.Register(
                () =>
                {
                    if (completion.TrySetCanceled(timeoutSource.Token))
                        writeLog($"Cast request timed out: requestId={id}");
                });
            return await completion.Task;
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public Task SendJsonAsync(
        string @namespace,
        string destinationId,
        JsonObject payload,
        CancellationToken cancellationToken = default) =>
        SendAsync(new CastMessage
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = SenderId,
            DestinationId = destinationId,
            Namespace = @namespace,
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8(payload.ToJsonString())
        }, cancellationToken);

    public async Task SendAsync(
        CastMessage message,
        CancellationToken cancellationToken = default)
    {
        await sendLock.WaitAsync(cancellationToken);
        try
        {
            writeLog($"Cast send: ns={message.Namespace}; destination={message.DestinationId}");
            await transport.SendAsync(message, cancellationToken);
        }
        finally
        {
            sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (lifetime is not null)
            lifetime.Cancel();
        if (reader is not null)
        {
            try { await reader; }
            catch (Exception ex) { writeLog($"Cast reader stopped: {ex.Message}"); }
        }
        foreach (var item in pending.Values)
            item.TrySetException(new IOException("Cast connection closed."));
        lifetime?.Dispose();
        sendLock.Dispose();
        await transport.DisposeAsync();
        writeLog("Cast connection closed");
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var message = await transport.ReceiveAsync(cancellationToken);
                MessageReceived?.Invoke(message);
                if (message.Namespace == HeartbeatNamespace)
                {
                    await HandleHeartbeatAsync(message, cancellationToken);
                    continue;
                }
                if (!message.HasPayloadUtf8 || message.PayloadUtf8.Length == 0)
                    continue;
                JsonObject? json;
                try { json = JsonNode.Parse(message.PayloadUtf8.ToStringUtf8()) as JsonObject; }
                catch (JsonException ex)
                {
                    writeLog($"Cast JSON parse failed: {ex.Message}");
                    continue;
                }
                if (json is not null
                    && TryGetRequestId(json, out var id)
                    && pending.TryGetValue(id, out var completion))
                    completion.TrySetResult(json);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            writeLog($"Cast remote disconnect: {ex.Message}");
            foreach (var item in pending.Values)
                item.TrySetException(ex);
            Disconnected?.Invoke(ex);
        }
    }

    private async Task HandleHeartbeatAsync(
        CastMessage message,
        CancellationToken cancellationToken)
    {
        if (!message.HasPayloadUtf8)
            return;

        JsonObject? json;
        try
        {
            json = JsonNode.Parse(message.PayloadUtf8.ToStringUtf8()) as JsonObject;
        }
        catch (JsonException ex)
        {
            writeLog($"Cast heartbeat JSON parse failed: {ex.Message}");
            return;
        }

        if (string.Equals(ReadString(json?["type"]), "PING", StringComparison.OrdinalIgnoreCase))
        {
            await SendJsonAsync(
                HeartbeatNamespace,
                message.SourceId,
                new JsonObject { ["type"] = "PONG" },
                cancellationToken);
            writeLog("Cast heartbeat PONG sent");
        }
    }

    private static bool TryGetRequestId(JsonObject? json, out int requestId)
    {
        requestId = 0;
        return json?["requestId"] is JsonValue value
            && value.TryGetValue(out requestId)
            && requestId > 0;
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result)
            ? result
            : null;

    private int NextRequestId()
    {
        for (var attempt = 0; attempt < int.MaxValue; attempt++)
        {
            var candidate = Interlocked.Increment(ref requestId);
            if (candidate <= 0)
            {
                Interlocked.CompareExchange(ref requestId, 0, candidate);
                continue;
            }

            if (!pending.ContainsKey(candidate))
                return candidate;
        }

        throw new InvalidOperationException("No Cast request IDs are available.");
    }
}

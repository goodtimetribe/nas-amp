using System.Text.Json;
using System.Text.Json.Nodes;
using NasAmp.Cast.Protocol;

namespace NasAmp.Cast;

public sealed record CastReceiverApplication(
    string AppId,
    string? SessionId,
    string? TransportId,
    string? DisplayName,
    string? StatusText);

public sealed record CastReceiverStatus(
    IReadOnlyList<CastReceiverApplication> Applications,
    float? VolumeLevel,
    bool? IsMuted,
    JsonObject Raw);

public sealed record CastMediaStatus(
    int? RequestId,
    int? MediaSessionId,
    string? PlayerState,
    double? CurrentTime,
    string? IdleReason,
    string? ContentId,
    JsonObject Raw);

public sealed class CastReceiverSession(
    CastEndpoint endpoint,
    ICastTransportFactory transportFactory,
    Action<string>? log = null,
    TimeSpan? heartbeatInterval = null) : IAsyncDisposable
{
    public const string DefaultMediaReceiverAppId =
        CastProtocolConstants.DefaultMediaReceiverApplicationId;
    public const string ReceiverNamespace = CastProtocolConstants.ReceiverNamespace;
    public const string HeartbeatNamespace = CastProtocolConstants.HeartbeatNamespace;

    private readonly Action<string> writeLog = log ?? (_ => { });
    private readonly TimeSpan heartbeatPeriod = heartbeatInterval ?? TimeSpan.FromSeconds(5);
    private CastConnection? connection;
    private CancellationTokenSource? heartbeatCancellation;
    private Task? heartbeat;
    private int disposed;
    private TaskCompletionSource<CastReceiverStatus>? statusUpdate;
    private TaskCompletionSource<CastMediaStatus>? mediaStatusUpdate;

    public CastReceiverApplication? CurrentApplication { get; private set; }
    public CastReceiverStatus? CurrentReceiverStatus { get; private set; }
    public CastMediaStatus? CurrentMediaStatus { get; private set; }
    public event Action<Exception>? Disconnected;
    public event Action<CastReceiverStatus>? ReceiverStatusReceived;
    public event Action<CastMediaStatus>? MediaStatusReceived;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var newConnection = new CastConnection(
            await transportFactory.ConnectAsync(endpoint, cancellationToken), writeLog);
        connection = newConnection;
        newConnection.MessageReceived += OnMessageReceived;
        newConnection.Disconnected += OnDisconnected;
        try
        {
            await newConnection.ConnectAsync(cancellationToken);
            heartbeatCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            heartbeat = HeartbeatLoopAsync(heartbeatCancellation.Token);
            writeLog($"Cast receiver session connected to {endpoint.MdnsHost}:{endpoint.Port}");
        }
        catch
        {
            newConnection.MessageReceived -= OnMessageReceived;
            newConnection.Disconnected -= OnDisconnected;
            await newConnection.DisposeAsync();
            connection = null;
            throw;
        }
    }

    public async Task<CastReceiverStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        writeLog("Cast GET_STATUS sent");
        var response = await connection!.RequestAsync(
            ReceiverNamespace,
            new JsonObject { ["type"] = "GET_STATUS" },
            cancellationToken: cancellationToken);
        var status = ParseStatus(response);
        PublishReceiverStatus(status);
        return status;
    }

    public async Task<CastReceiverApplication> EnsureDefaultMediaReceiverAsync(
        CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(cancellationToken);
        var existing = status.Applications.FirstOrDefault(application =>
            string.Equals(application.AppId, DefaultMediaReceiverAppId,
                StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            CurrentApplication = existing;
            writeLog(
                $"Cast CC1AD845 already running: sessionId={existing.SessionId}; " +
                $"transportId={existing.TransportId}");
            await ConnectToApplicationAsync(existing, cancellationToken);
            return existing;
        }

        writeLog($"Cast CC1AD845 launch requested");
        EnsureConnected();
        var waiter = new TaskCompletionSource<CastReceiverStatus>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (statusUpdate is not null)
            throw new InvalidOperationException("A Cast receiver launch is already pending.");
        statusUpdate = waiter;
        try
        {
            var response = await connection!.RequestAsync(
                ReceiverNamespace,
                new JsonObject { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiverAppId },
                cancellationToken: cancellationToken);
            if (string.Equals(ReadString(response["type"]), "ERROR", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Cast CC1AD845 launch was rejected: {ReadString(response["reason"]) ?? "unknown error"}.");

            var launch = ParseApplication(response["result"] as JsonObject)
                ?? FindDefaultApplication(response["status"]?["applications"] as JsonArray);
            if (launch is null || string.IsNullOrWhiteSpace(launch.SessionId)
                || string.IsNullOrWhiteSpace(launch.TransportId))
            {
                var updatedStatus = await waiter.Task.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    cancellationToken);
                launch = FindDefaultApplication(updatedStatus.Applications);
            }

            if (launch is null
                || string.IsNullOrWhiteSpace(launch.SessionId)
                || string.IsNullOrWhiteSpace(launch.TransportId))
                throw new InvalidDataException(
                    "Cast CC1AD845 launch did not produce a complete application status.");

            CurrentApplication = launch;
            writeLog(
                $"Cast CC1AD845 launch succeeded: sessionId={launch.SessionId}; " +
                $"transportId={launch.TransportId}");
            await ConnectToApplicationAsync(launch, cancellationToken);
            return launch;
        }
        finally
        {
            if (ReferenceEquals(statusUpdate, waiter))
                statusUpdate = null;
        }
    }

    public async Task<CastMediaStatus> LoadAsync(
        Uri contentId,
        string contentType,
        string? title = null,
        string? artist = null,
        string? album = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var application = CurrentApplication
            ?? throw new InvalidOperationException("The Default Media Receiver is not connected.");
        if (string.IsNullOrWhiteSpace(application.TransportId))
            throw new InvalidDataException("The Default Media Receiver has no transportId.");

        var waiter = new TaskCompletionSource<CastMediaStatus>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (mediaStatusUpdate is not null)
            throw new InvalidOperationException("A Cast media load is already pending.");
        mediaStatusUpdate = waiter;
        try
        {
            var media = new JsonObject
            {
                ["contentId"] = contentId.AbsoluteUri,
                ["streamType"] = "BUFFERED",
                ["contentType"] = contentType
            };
            if (title is not null || artist is not null || album is not null)
            {
                var metadata = new JsonObject { ["type"] = 3 };
                if (title is not null) metadata["title"] = title;
                if (artist is not null) metadata["artist"] = artist;
                if (album is not null) metadata["albumName"] = album;
                media["metadata"] = metadata;
            }

            writeLog($"Cast LOAD sent: contentType={contentType}; contentId={contentId}");
            var response = await connection!.RequestAsync(
                CastProtocolConstants.MediaNamespace,
                new JsonObject
                {
                    ["type"] = "LOAD",
                    ["media"] = media,
                    ["autoplay"] = true,
                    ["currentTime"] = 0
                },
                application.TransportId,
                cancellationToken: cancellationToken);

            if (string.Equals(ReadString(response["type"]), "LOAD_FAILED",
                    StringComparison.OrdinalIgnoreCase)
                || string.Equals(ReadString(response["type"]), "LOAD_CANCELLED",
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Cast media load was rejected: {ReadString(response["reason"]) ?? "unknown error"}.");

            var status = ParseMediaStatuses(response).FirstOrDefault();
            if (!IsUsableMediaStatus(status))
                status = await waiter.Task.WaitAsync(
                    TimeSpan.FromSeconds(15),
                    cancellationToken);
            if (string.Equals(status!.PlayerState, "IDLE", StringComparison.OrdinalIgnoreCase)
                && status.IdleReason is not null)
                throw new InvalidDataException(
                    $"Cast media load entered IDLE: {status.IdleReason}.");
            return status;
        }
        finally
        {
            if (ReferenceEquals(mediaStatusUpdate, waiter))
                mediaStatusUpdate = null;
        }
    }

    public Task<JsonObject> SendMediaCommandAsync(
        JsonObject payload,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var application = CurrentApplication
            ?? throw new InvalidOperationException("The Default Media Receiver is not connected.");
        if (string.IsNullOrWhiteSpace(application.TransportId))
            throw new InvalidDataException("The Default Media Receiver has no transportId.");

        return connection!.RequestAsync(
            CastProtocolConstants.MediaNamespace,
            payload,
            application.TransportId,
            cancellationToken: cancellationToken);
    }

    public async Task<CastReceiverStatus> SetVolumeAsync(
        float? level = null,
        bool? muted = null,
        CancellationToken cancellationToken = default)
    {
        if (level is null && muted is null)
            throw new ArgumentException("A volume level or mute state is required.");
        if (level is { } value && (value < 0f || value > 1f))
            throw new ArgumentOutOfRangeException(nameof(level), "Cast volume must be between 0 and 1.");

        EnsureConnected();
        var volume = new JsonObject();
        if (level is { } absoluteLevel)
            volume["level"] = absoluteLevel;
        if (muted is { } muteState)
            volume["muted"] = muteState;

        var payload = new JsonObject
        {
            ["type"] = "SET_VOLUME",
            ["volume"] = volume
        };
        JsonObject response;
        try
        {
            response = await connection!.RequestAsync(
                ReceiverNamespace,
                payload,
                CastConnection.ReceiverId,
                cancellationToken: cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Cast SET_VOLUME timed out.");
        }
        if (string.Equals(ReadString(response["type"]), "ERROR",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Cast SET_VOLUME was rejected: {ReadString(response["reason"]) ?? "unknown error"}.");

        var status = ParseStatus(response);
        if (string.Equals(ReadString(response["type"]), "RECEIVER_STATUS",
                StringComparison.OrdinalIgnoreCase))
            PublishReceiverStatus(status);
        writeLog($"Cast SET_VOLUME sent: requestId={ReadInt(payload["requestId"])}");
        return status;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (heartbeatCancellation is not null)
            heartbeatCancellation.Cancel();
        if (heartbeat is not null)
        {
            try { await heartbeat; }
            catch (Exception ex) { writeLog($"Cast heartbeat stopped: {ex.Message}"); }
        }
        heartbeatCancellation?.Dispose();
        if (connection is not null)
        {
            connection.MessageReceived -= OnMessageReceived;
            connection.Disconnected -= OnDisconnected;
            await connection.DisposeAsync();
        }
    }

    private void OnDisconnected(Exception exception) =>
        Disconnected?.Invoke(exception);

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(heartbeatPeriod, cancellationToken);
                EnsureConnected();
                await connection!.SendJsonAsync(
                    HeartbeatNamespace,
                    CastConnection.ReceiverId,
                    new JsonObject { ["type"] = "PING" },
                    cancellationToken);
                writeLog("Cast heartbeat PING sent");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            writeLog($"Cast heartbeat timeout or failure: {ex.Message}");
        }
    }

    private static CastReceiverApplication? ParseApplication(JsonObject? app)
    {
        if (app is null)
            return null;
        var appId = ReadString(app["appId"]);
        var sessionId = ReadString(app["sessionId"]);
        var transportId = ReadString(app["transportId"]);
        return string.IsNullOrWhiteSpace(appId)
            ? null
            : new(
                appId,
                sessionId,
                transportId,
                ReadString(app["displayName"]),
                ReadString(app["statusText"]));
    }

    private static CastReceiverApplication? FindDefaultApplication(
        JsonArray? applications) =>
        applications?
            .OfType<JsonObject>()
            .Select(ParseApplication)
            .FirstOrDefault(application =>
                application is not null
                && string.Equals(application.AppId, DefaultMediaReceiverAppId,
                    StringComparison.OrdinalIgnoreCase));

    private static CastReceiverApplication? FindDefaultApplication(
        IReadOnlyList<CastReceiverApplication> applications) =>
        applications.FirstOrDefault(application =>
            string.Equals(application.AppId, DefaultMediaReceiverAppId,
                StringComparison.OrdinalIgnoreCase));

    private static CastReceiverStatus ParseStatus(JsonObject response)
    {
        var applications = new List<CastReceiverApplication>();
        if (response["status"]?["applications"] is JsonArray array)
        {
            foreach (var item in array.OfType<JsonObject>())
            {
                var appId = ReadString(item["appId"]);
                if (!string.IsNullOrWhiteSpace(appId))
                {
                    applications.Add(new(
                        appId,
                        ReadString(item["sessionId"]),
                        ReadString(item["transportId"]),
                        ReadString(item["displayName"]),
                        ReadString(item["statusText"])));
                }
            }
        }

        var volume = response["status"]?["volume"] as JsonObject;
        return new(
            applications,
            ReadFloat(volume?["level"]),
            ReadBool(volume?["muted"]),
            response);
    }

    private void LogStatus(CastReceiverStatus status)
    {
        writeLog(
            $"Cast RECEIVER_STATUS received: volume={Format(status.VolumeLevel)}; " +
            $"muted={Format(status.IsMuted)}; applications={status.Applications.Count}");
        foreach (var application in status.Applications)
        {
            writeLog(
                $"Cast application: id={application.AppId}; " +
                $"displayName={Format(application.DisplayName)}; " +
                $"statusText={Format(application.StatusText)}; " +
                $"sessionId={Format(application.SessionId)}; " +
                $"transportId={Format(application.TransportId)}");
        }
    }

    private void OnMessageReceived(CastMessage message)
    {
        if (!message.HasPayloadUtf8)
            return;

        try
        {
            if (JsonNode.Parse(message.PayloadUtf8.ToStringUtf8()) is not JsonObject payload)
                return;

            if (message.Namespace == ReceiverNamespace
                && string.Equals(ReadString(payload["type"]), "RECEIVER_STATUS",
                    StringComparison.OrdinalIgnoreCase))
            {
                var status = ParseStatus(payload);
                PublishReceiverStatus(status);
                statusUpdate?.TrySetResult(status);
                return;
            }

            if (message.Namespace == CastProtocolConstants.MediaNamespace
                && string.Equals(ReadString(payload["type"]), "MEDIA_STATUS",
                    StringComparison.OrdinalIgnoreCase))
            {
                foreach (var mediaStatus in ParseMediaStatuses(payload))
                {
                    CurrentMediaStatus = mediaStatus;
                    writeLog(
                        $"Cast MEDIA_STATUS received: state={Format(mediaStatus.PlayerState)}; " +
                        $"mediaSessionId={Format(mediaStatus.MediaSessionId)}; " +
                        $"currentTime={Format(mediaStatus.CurrentTime)}; " +
                        $"idleReason={Format(mediaStatus.IdleReason)}");
                    MediaStatusReceived?.Invoke(mediaStatus);
                    mediaStatusUpdate?.TrySetResult(mediaStatus);
                }

            }
        }
        catch (JsonException ex)
        {
            writeLog($"Cast RECEIVER_STATUS parse failed: {ex.Message}");
        }

    }

    private void PublishReceiverStatus(CastReceiverStatus status)
    {
        CurrentReceiverStatus = status;
        LogStatus(status);
        ReceiverStatusReceived?.Invoke(status);
    }

    private static IReadOnlyList<CastMediaStatus> ParseMediaStatuses(JsonObject payload)
    {
        var requestId = ReadInt(payload["requestId"]);
        if (payload["status"] is not JsonArray statuses)
            return [];

        return statuses.OfType<JsonObject>().Select(status => new CastMediaStatus(
            requestId,
            ReadInt(status["mediaSessionId"]),
            ReadString(status["playerState"]),
            ReadDouble(status["currentTime"]),
            ReadString(status["idleReason"]),
            ReadString(status["media"]?["contentId"]),
            status)).ToList();
    }

    private static bool IsUsableMediaStatus(CastMediaStatus? status) =>
        status is not null
        && (string.Equals(status.PlayerState, "BUFFERING", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status.PlayerState, "PLAYING", StringComparison.OrdinalIgnoreCase)
            || status.MediaSessionId is not null);

    private async Task ConnectToApplicationAsync(
        CastReceiverApplication application,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(application.TransportId))
            throw new InvalidDataException(
                $"Cast application {application.AppId} did not provide a transportId.");

        await connection!.SendJsonAsync(
            CastProtocolConstants.ConnectionNamespace,
            application.TransportId,
            new JsonObject { ["type"] = "CONNECT" },
            cancellationToken);
        writeLog($"Cast application channel established: transportId={application.TransportId}");
    }

    private static string Format<T>(T? value) =>
        value is null ? "(missing)" : value.ToString()!;

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result)
            ? result
            : null;

    private static float? ReadFloat(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<float>(out var result))
            return result;
        return value.TryGetValue<double>(out var doubleResult)
            ? (float)doubleResult
            : null;
    }

    private static bool? ReadBool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result)
            ? result
            : null;

    private static int? ReadInt(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var result)
            ? result
            : null;

    private static double? ReadDouble(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<double>(out var result))
            return result;
        return value.TryGetValue<float>(out var floatResult)
            ? floatResult
            : null;
    }

    private void EnsureConnected() =>
        _ = connection ?? throw new InvalidOperationException("Cast receiver session is not connected.");
}

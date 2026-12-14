using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace NasAmp.Media;

public sealed record LocalMediaRegistration(
    string Id,
    Uri Source,
    string ContentType);

public interface ILocalMediaServer : IAsyncDisposable
{
    LocalMediaRegistration Register(Uri source, string contentType);
    Task<Uri> StartAsync(IPAddress bindAddress, CancellationToken cancellationToken = default);
    Uri GetMediaUrl(string id);
    void Release(string id);
}

public sealed class LocalMediaServer(
    HttpClient httpClient,
    Action<string>? log = null,
    int maximumRegistrations = 16) : ILocalMediaServer
{
    private const int MaximumRequestBytes = 16 * 1024;
    private readonly Action<string> writeLog = log ?? (_ => { });
    private readonly Dictionary<string, LocalMediaRegistration> registrations = [];
    private readonly object sync = new();
    private readonly HttpClient http = httpClient;
    private readonly int maxRegistrations = maximumRegistrations;
    private TcpListener? listener;
    private CancellationTokenSource? lifetime;
    private Task? acceptLoop;
    private Uri? baseAddress;
    private int disposed;

    public LocalMediaRegistration Register(Uri source, string contentType)
    {
        if (source.Scheme != Uri.UriSchemeHttp
            && source.Scheme != Uri.UriSchemeHttps
            && source.Scheme != Uri.UriSchemeFile)
            throw new NotSupportedException($"Media source scheme '{source.Scheme}' is not supported.");
        if (source.IsFile && !File.Exists(source.LocalPath))
            throw new FileNotFoundException("The selected media file was not found.", source.LocalPath);

        lock (sync)
        {
            if (registrations.Count >= maxRegistrations)
                throw new InvalidOperationException("The local media server has reached its registration limit.");

            var id = CreateId();
            var registration = new LocalMediaRegistration(id, source, contentType);
            registrations.Add(id, registration);
            writeLog($"Media registered: id={id}; contentType={contentType}");
            return registration;
        }
    }

    public Task<Uri> StartAsync(
        IPAddress bindAddress,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (baseAddress is not null)
            {
                if (!IPAddress.TryParse(baseAddress.Host, out var existing)
                    || !existing.Equals(bindAddress))
                    throw new InvalidOperationException(
                        $"Media server is already bound to {baseAddress.Host}.");
                return Task.FromResult(baseAddress);
            }

            writeLog($"Media server starting: bindAddress={bindAddress}");
            listener = new TcpListener(bindAddress, 0);
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            baseAddress = new Uri($"http://{endpoint.Address}:{endpoint.Port}/");
            lifetime = new CancellationTokenSource();
            acceptLoop = AcceptLoopAsync(lifetime.Token);
            writeLog(
                $"Media server listening: address={endpoint.Address}; port={endpoint.Port}");
            return Task.FromResult(baseAddress);
        }
    }

    public Uri GetMediaUrl(string id)
    {
        lock (sync)
        {
            if (baseAddress is null)
                throw new InvalidOperationException("The local media server is not running.");
            if (!registrations.ContainsKey(id))
                throw new KeyNotFoundException($"Media registration '{id}' was not found.");
            return new Uri(baseAddress, $"media/{id}");
        }
    }

    public void Release(string id)
    {
        lock (sync)
        {
            if (registrations.Remove(id))
                writeLog($"Media registration released: id={id}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        lifetime?.Cancel();
        listener?.Stop();
        if (acceptLoop is not null)
        {
            try { await acceptLoop; }
            catch (Exception ex) { writeLog($"Media server failure: {ex.Message}"); }
        }
        lifetime?.Dispose();
        lock (sync)
        {
            registrations.Clear();
            baseAddress = null;
        }
        writeLog("Media server stopped");
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener!.AcceptTcpClientAsync(cancellationToken);
                _ = HandleClientSafelyAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            writeLog($"Media server failure: {ex.Message}");
        }
    }

    private async Task HandleClientSafelyAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        try
        {
            await HandleClientAsync(client, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
        {
            writeLog($"Media request failed: {ex.Message}");
        }
        finally
        {
            client.Dispose();
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        await using var stream = client.GetStream();
        var request = await ReadRequestAsync(stream, cancellationToken);
        var clientAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString()
            ?? "(unknown)";
        var path = request.Target.Split('?', 2)[0];
        var prefix = "/media/";
        var id = path.StartsWith(prefix, StringComparison.Ordinal)
            ? path[prefix.Length..]
            : string.Empty;
        writeLog(
            $"Media request received: client={clientAddress}; method={request.Method}; " +
            $"id={id}");

        if (request.Method is not ("GET" or "HEAD"))
        {
            await WriteErrorAsync(stream, 405, "Method Not Allowed", cancellationToken);
            writeLog($"Media response: status=405; id={id}");
            return;
        }

        LocalMediaRegistration? registration;
        lock (sync)
            registrations.TryGetValue(id, out registration);
        if (registration is null || string.IsNullOrEmpty(id) || id.Contains('/'))
        {
            await WriteErrorAsync(stream, 404, "Not Found", cancellationToken);
            writeLog($"Media response: status=404; id={id}");
            return;
        }

        var range = ParseRange(request.Headers.GetValueOrDefault("Range"));
        if (range.IsInvalid)
        {
            await WriteErrorAsync(stream, 416, "Range Not Satisfiable", cancellationToken);
            writeLog($"Media response: status=416; id={id}");
            return;
        }

        await ServeRegistrationAsync(
            stream,
            registration,
            request.Method == "HEAD",
            range,
            cancellationToken);
    }

    private async Task ServeRegistrationAsync(
        NetworkStream clientStream,
        LocalMediaRegistration registration,
        bool headOnly,
        ByteRange range,
        CancellationToken cancellationToken)
    {
        if (registration.Source.IsFile)
        {
            await ServeFileAsync(clientStream, registration, headOnly, range, cancellationToken);
            return;
        }

        await ServeHttpSourceAsync(clientStream, registration, headOnly, range, cancellationToken);
    }

    private async Task ServeFileAsync(
        NetworkStream clientStream,
        LocalMediaRegistration registration,
        bool headOnly,
        ByteRange range,
        CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(registration.Source.LocalPath);
        if (!fileInfo.Exists)
        {
            await WriteErrorAsync(clientStream, 404, "Not Found", cancellationToken);
            writeLog($"Media response: status=404; id={registration.Id}");
            return;
        }

        var resolved = ResolveRange(range, fileInfo.Length);
        if (resolved.IsInvalid)
        {
            await WriteErrorAsync(clientStream, 416, "Range Not Satisfiable", cancellationToken);
            writeLog($"Media response: status=416; id={registration.Id}");
            return;
        }

        await using var file = new FileStream(
            fileInfo.FullName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await WriteHeadersAsync(
            clientStream,
            resolved.IsPartial ? 206 : 200,
            resolved.Length,
            registration.ContentType,
            resolved.IsPartial ? $"bytes {resolved.Start}-{resolved.End}/{fileInfo.Length}" : null,
            cancellationToken);
        if (!headOnly)
        {
            file.Position = resolved.Start;
            await CopyExactlyAsync(file, clientStream, resolved.Length, cancellationToken);
        }
        writeLog(
            $"Media response: status={(resolved.IsPartial ? 206 : 200)}; " +
            $"id={registration.Id}; bytes={resolved.Length}" +
            $"{(resolved.IsPartial ? $"; range=bytes={resolved.Start}-{resolved.End}" : string.Empty)}");
        writeLog($"Media request completed: id={registration.Id}");
    }

    private async Task ServeHttpSourceAsync(
        NetworkStream clientStream,
        LocalMediaRegistration registration,
        bool headOnly,
        ByteRange range,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            headOnly ? HttpMethod.Head : HttpMethod.Get,
            registration.Source);
        if (!range.IsNone)
            request.Headers.Range = new RangeHeaderValue(range.Start, range.End);

        using var response = await http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (range.IsRequested && response.StatusCode != HttpStatusCode.PartialContent)
        {
            await WriteErrorAsync(
                clientStream,
                416,
                "Range Not Satisfiable",
                cancellationToken);
            writeLog($"Media response: status=416; id={registration.Id}");
            return;
        }
        if (!response.IsSuccessStatusCode)
        {
            await WriteErrorAsync(
                clientStream,
                (int)response.StatusCode,
                response.ReasonPhrase ?? "Upstream Error",
                cancellationToken);
            writeLog($"Media response: status={(int)response.StatusCode}; id={registration.Id}");
            return;
        }

        var length = response.Content.Headers.ContentLength;
        if (range.IsRequested && response.Content.Headers.ContentRange is { } contentRange)
        {
            var resolved = ResolveRange(
                range,
                contentRange.Length ?? (contentRange.To ?? -1) + 1);
            if (resolved.IsInvalid)
            {
                await WriteErrorAsync(clientStream, 416, "Range Not Satisfiable", cancellationToken);
                return;
            }

            length = contentRange.Length is { } total
                ? resolved.Length
                : response.Content.Headers.ContentLength;
            await WriteHeadersAsync(
                clientStream,
                206,
                length ?? 0,
                registration.ContentType,
                $"bytes {contentRange.From}-{contentRange.To}/{contentRange.Length?.ToString() ?? "*"}",
                cancellationToken);
        }
        else
        {
            await WriteHeadersAsync(
                clientStream,
                200,
                length,
                registration.ContentType,
                null,
                cancellationToken);
        }

        if (!headOnly)
            await response.Content.CopyToAsync(clientStream, cancellationToken);
        writeLog(
            $"Media response: status={(range.IsRequested ? 206 : 200)}; " +
            $"id={registration.Id}; bytes={length?.ToString() ?? "(streamed)"}");
        writeLog($"Media request completed: id={registration.Id}");
    }

    private static async Task<HttpRequest> ReadRequestAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(1024);
        var buffer = new byte[1];
        while (bytes.Count < MaximumRequestBytes)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken);
            if (count == 0)
                throw new EndOfStreamException("Media client closed before sending a request.");
            bytes.Add(buffer[0]);
            if (bytes.Count >= 4
                && bytes[^4] == '\r' && bytes[^3] == '\n'
                && bytes[^2] == '\r' && bytes[^1] == '\n')
                break;
        }

        if (bytes.Count >= MaximumRequestBytes)
            throw new InvalidDataException("Media request headers are too large.");

        var text = Encoding.ASCII.GetString([.. bytes]);
        var lines = text.Split(["\r\n"], StringSplitOptions.None);
        var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length != 3)
            throw new InvalidDataException("Malformed media request line.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0)
                continue;
            var separator = line.IndexOf(':');
            if (separator <= 0)
                continue;
            headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return new HttpRequest(requestLine[0].ToUpperInvariant(), requestLine[1], headers);
    }

    private static ByteRange ParseRange(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return ByteRange.None;
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return ByteRange.Invalid;

        var range = value[6..].Trim();
        if (range.Contains(','))
            return ByteRange.Invalid;
        range = range.Trim();
        var separator = range.IndexOf('-');
        if (separator < 0 || range[(separator + 1)..].Contains('-'))
            return ByteRange.Invalid;
        var startText = range[..separator].Trim();
        var endText = range[(separator + 1)..].Trim();
        if (startText.Length == 0)
            return long.TryParse(endText, out var suffix) && suffix > 0
                ? ByteRange.Suffix(suffix)
                : ByteRange.Invalid;
        if (!long.TryParse(startText, out var start) || start < 0)
            return ByteRange.Invalid;
        if (endText.Length == 0)
            return ByteRange.OpenEnded(start);
        return long.TryParse(endText, out var end) && end >= start
            ? ByteRange.Closed(start, end)
            : ByteRange.Invalid;
    }

    private static ByteRange ResolveRange(ByteRange range, long length)
    {
        if (length < 0)
            return range.IsRequested ? ByteRange.Invalid : ByteRange.None;
        if (!range.IsRequested)
            return ByteRange.Closed(0, Math.Max(0, length - 1), false);
        if (length == 0)
            return ByteRange.Invalid;
        if (range.IsSuffix)
        {
            var suffixLength = Math.Min(range.Start, length);
            return ByteRange.Closed(length - suffixLength, length - 1);
        }
        if (range.Start >= length)
            return ByteRange.Invalid;
        var end = range.End ?? length - 1;
        return ByteRange.Closed(range.Start, Math.Min(end, length - 1));
    }

    private static async Task WriteHeadersAsync(
        NetworkStream stream,
        int status,
        long? length,
        string contentType,
        string? contentRange,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(' ')
            .Append(status == 206 ? "Partial Content" : "OK").Append("\r\n")
            .Append("Content-Type: ").Append(contentType).Append("\r\n")
            .Append("Accept-Ranges: bytes\r\n")
            .Append("Connection: close\r\n");
        if (length is { } value)
            builder.Append("Content-Length: ").Append(value).Append("\r\n");
        if (contentRange is not null)
            builder.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        builder.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), cancellationToken);
    }

    private static async Task WriteErrorAsync(
        NetworkStream stream,
        int status,
        string reason,
        CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes($"{status} {reason}\n");
        var headers = $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: text/plain\r\nContent-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }

    private static async Task CopyExactlyAsync(
        Stream source,
        Stream destination,
        long count,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (count > 0)
        {
            var read = await source.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)),
                cancellationToken);
            if (read == 0)
                throw new EndOfStreamException("Media source ended before Content-Length.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            count -= read;
        }
    }

    private string CreateId()
    {
        while (true)
        {
            var id = Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();
            if (!registrations.ContainsKey(id))
                return id;
        }
    }

    private sealed record HttpRequest(
        string Method,
        string Target,
        IReadOnlyDictionary<string, string> Headers);

    private readonly record struct ByteRange(
        long Start,
        long? End,
        bool IsRequested,
        bool IsInvalid,
        bool IsSuffix)
    {
        public bool IsNone => !IsRequested;
        public bool IsPartial => IsRequested;
        public long Length => End is { } end ? end - Start + 1 : 0;

        public static ByteRange None => new(0, null, false, false, false);
        public static ByteRange Invalid => new(0, null, true, true, false);
        public static ByteRange Suffix(long length) => new(length, null, true, false, true);
        public static ByteRange OpenEnded(long start) => new(start, null, true, false, false);
        public static ByteRange Closed(long start, long end, bool partial = true) =>
            new(start, end, partial, false, false);
    }
}

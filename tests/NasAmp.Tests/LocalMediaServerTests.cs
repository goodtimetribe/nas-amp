using System.Net;
using System.Net.Sockets;
using System.Text;
using NasAmp.Media;
using Xunit;

namespace NasAmp.Tests;

public sealed class LocalMediaServerTests
{
    [Fact]
    public async Task RegisteredFileSupportsGetAndHead()
    {
        var path = CreateMediaFile("0123456789");
        try
        {
            await using var server = new LocalMediaServer(new HttpClient());
            var registration = server.Register(new Uri(path), "audio/mpeg");
            var address = await server.StartAsync(IPAddress.Loopback);

            var get = await SendAsync(address, $"GET /media/{registration.Id} HTTP/1.1\r\nHost: test\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200 OK", get);
            Assert.Contains("Content-Length: 10", get);
            Assert.Contains("Accept-Ranges: bytes", get);
            Assert.EndsWith("\r\n\r\n0123456789", get);

            var head = await SendAsync(address, $"HEAD /media/{registration.Id} HTTP/1.1\r\nHost: test\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200 OK", head);
            Assert.Contains("Content-Length: 10", head);
            Assert.EndsWith("\r\n\r\n", head);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ValidRangesReturnPartialContent()
    {
        var path = CreateMediaFile("0123456789");
        try
        {
            await using var server = new LocalMediaServer(new HttpClient());
            var registration = server.Register(new Uri(path), "audio/mpeg");
            var address = await server.StartAsync(IPAddress.Loopback);

            var first = await SendAsync(
                address,
                $"GET /media/{registration.Id} HTTP/1.1\r\nHost: test\r\nRange: bytes=0-2\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 206 Partial Content", first);
            Assert.Contains("Content-Range: bytes 0-2/10", first);
            Assert.EndsWith("\r\n\r\n012", first);

            var suffix = await SendAsync(
                address,
                $"GET /media/{registration.Id} HTTP/1.1\r\nHost: test\r\nRange: bytes=-3\r\n\r\n");
            Assert.Contains("Content-Range: bytes 7-9/10", suffix);
            Assert.EndsWith("\r\n\r\n789", suffix);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task InvalidAndUnregisteredRequestsAreRejected()
    {
        var path = CreateMediaFile("0123456789");
        try
        {
            await using var server = new LocalMediaServer(new HttpClient());
            var registration = server.Register(new Uri(path), "audio/mpeg");
            var address = await server.StartAsync(IPAddress.Loopback);

            var invalid = await SendAsync(
                address,
                $"GET /media/{registration.Id} HTTP/1.1\r\nHost: test\r\nRange: bytes=99-100\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 416", invalid);

            var missing = await SendAsync(
                address,
                "GET /media/not-registered HTTP/1.1\r\nHost: test\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 404", missing);

            var traversal = await SendAsync(
                address,
                "GET /media/../secret HTTP/1.1\r\nHost: test\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 404", traversal);

            var method = await SendAsync(
                address,
                $"POST /media/{registration.Id} HTTP/1.1\r\nHost: test\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 405", method);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReleasingRegistrationPreventsLaterAccess()
    {
        var path = CreateMediaFile("audio");
        try
        {
            await using var server = new LocalMediaServer(new HttpClient());
            var registration = server.Register(new Uri(path), "audio/mpeg");
            var address = await server.StartAsync(IPAddress.Loopback);
            server.Release(registration.Id);

            var response = await SendAsync(
                address,
                $"GET /media/{registration.Id} HTTP/1.1\r\nHost: test\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 404", response);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string CreateMediaFile(string contents)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
        File.WriteAllText(path, contents, Encoding.ASCII);
        return path;
    }

    private static async Task<string> SendAsync(Uri address, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        await stream.FlushAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return Encoding.ASCII.GetString(memory.ToArray());
    }
}

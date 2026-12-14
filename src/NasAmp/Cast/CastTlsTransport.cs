using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using NasAmp.Cast.Protocol;

namespace NasAmp.Cast;

public sealed class CastTlsTransportFactory(
    Action<string>? log = null) : ICastTransportFactory
{
    public async Task<ICastTransport> ConnectAsync(
        CastEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        var transport = new CastTlsTransport(endpoint, log);
        try
        {
            await transport.ConnectAsync(cancellationToken);
            return transport;
        }
        catch (Exception ex)
        {
            (log ?? (_ => { }))(
                $"Cast connection failed: mdnsHost={endpoint.MdnsHost}; " +
                $"addresses=[{string.Join(",", endpoint.ConnectionAddresses)}]; " +
                $"port={endpoint.Port}: {ex.Message}");
            await transport.DisposeAsync();
            throw;
        }
    }
}

public sealed class CastTlsTransport(
    CastEndpoint endpoint,
    Action<string>? log = null) : ICastTransport
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    private readonly Action<string> writeLog = log ?? (_ => { });
    private TcpClient? client;
    private SslStream? ssl;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var connectTimeout = CreateTimeout(cancellationToken);
        Exception? lastFailure = null;
        var addresses = endpoint.ConnectionAddresses;
        if (addresses.Count == 0)
            throw new InvalidOperationException(
                $"Cast endpoint has no mDNS-resolved addresses: {endpoint.MdnsHost}:{endpoint.Port}");

        foreach (var address in addresses)
        {
            TcpClient? candidateClient = null;
            SslStream? candidateSsl = null;
            var tcpConnected = false;
            try
            {
                writeLog($"Cast TCP connecting: address={address}; port={endpoint.Port}");
                candidateClient = new TcpClient(address.AddressFamily);
                await candidateClient.ConnectAsync(address, endpoint.Port, connectTimeout.Token);
                tcpConnected = true;
                writeLog($"Cast TCP connection succeeded: {address}:{endpoint.Port}");

                writeLog(
                    $"Cast TLS starting: tcpEndpoint={address}:{endpoint.Port}; " +
                    $"logicalHost={endpoint.MdnsHost}");
                candidateSsl = new SslStream(
                    candidateClient.GetStream(),
                    false,
                    ValidateCertificate);
                await candidateSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = endpoint.MdnsHost,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, connectTimeout.Token);

                client = candidateClient;
                ssl = candidateSsl;
                candidateClient = null;
                candidateSsl = null;
                writeLog($"Cast TLS handshake succeeded: {address}:{endpoint.Port}");
                return;
            }
            catch (Exception ex) when (ex is SocketException or AuthenticationException
                or IOException)
            {
                lastFailure = ex;
                writeLog(
                    tcpConnected
                        ? $"Cast TLS handshake failed: {address}:{endpoint.Port}: {ex.Message}"
                        : $"Cast TCP connection failed: {address}:{endpoint.Port}: {ex.Message}");
                if (candidateSsl is not null)
                    await candidateSsl.DisposeAsync();
                candidateClient?.Dispose();
            }
        }

        throw new IOException(
            $"Cast could not connect to any discovered address for {endpoint.MdnsHost}:{endpoint.Port}.",
            lastFailure);
    }

    public async Task SendAsync(CastMessage message, CancellationToken cancellationToken = default)
    {
        if (ssl is null)
            throw new InvalidOperationException("Cast transport is not connected.");
        var frame = CastFraming.Frame(message);
        using var timeout = CreateTimeout(cancellationToken);
        await ssl.WriteAsync(frame, timeout.Token);
        await ssl.FlushAsync(timeout.Token);
    }

    public async Task<CastMessage> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (ssl is null)
            throw new InvalidOperationException("Cast transport is not connected.");
        using var timeout = CreateTimeout(cancellationToken);
        return await CastFraming.ReadFrameAsync(ssl, timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (ssl is not null)
            await ssl.DisposeAsync();
        client?.Dispose();
        ssl = null;
        client = null;
    }

    private bool ValidateCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (certificate is null)
            return false;
        if (errors == SslPolicyErrors.None)
            return true;

        // Cast receivers commonly use a self-signed certificate whose name
        // does not match the discovered host. Accept only that local-device
        // case, with a currently valid certificate and no unrelated errors.
        if (!IsLocalEndpoint(endpoint) ||
            (errors & ~(SslPolicyErrors.RemoteCertificateNameMismatch
                | SslPolicyErrors.RemoteCertificateChainErrors)) != 0)
            return false;

        using var certificate2 = new X509Certificate2(certificate);
        var now = DateTime.UtcNow;
        return certificate2.NotBefore <= now && certificate2.NotAfter >= now;
    }

    private static bool IsLocalEndpoint(CastEndpoint endpoint) =>
        endpoint.Addresses?.Any(IsPrivateAddress) == true
        || (IPAddress.TryParse(endpoint.MdnsHost, out var address) && IsPrivateAddress(address))
        || endpoint.MdnsHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrivateAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal;

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OperationTimeout);
        return timeout;
    }
}

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace NasAmp.Discovery;

public sealed record SsdpAdvertisement(
    Uri Location,
    string? UniqueServiceName,
    TimeSpan? MaxAge,
    string? SearchTarget = null,
    string? Server = null);

public interface ISsdpDiscoveryTransport
{
    Task<IReadOnlyList<SsdpAdvertisement>> SearchAsync(
        string searchTarget,
        CancellationToken cancellationToken = default);

    Task<string> GetDescriptionAsync(
        Uri location,
        CancellationToken cancellationToken = default);
}

public sealed class UdpSsdpDiscoveryTransport(
    HttpClient httpClient,
    Action<string>? log = null) : ISsdpDiscoveryTransport
{
    private const string MulticastAddress = "239.255.255.250";
    private const int Port = 1900;
    private static readonly TimeSpan ReceiveWindow = TimeSpan.FromSeconds(4);
    private readonly Action<string> writeLog = log ?? (_ => { });

    public async Task<IReadOnlyList<SsdpAdvertisement>> SearchAsync(
        string searchTarget,
        CancellationToken cancellationToken = default)
    {
        writeLog($"SSDP search started; ST={searchTarget}");
        var addresses = GetUsableIpv4Addresses();
        writeLog($"SSDP interfaces: {addresses.Count} ({string.Join(", ", addresses)})");
        if (addresses.Count == 0)
            return [];

        var searches = addresses.Select(address =>
            SearchOnInterfaceSafelyAsync(address, searchTarget, cancellationToken));
        var responses = (await Task.WhenAll(searches)).SelectMany(result => result).ToList();
        writeLog($"SSDP responses received: {responses.Count}");
        return responses;
    }

    private async Task<IReadOnlyList<SsdpAdvertisement>> SearchOnInterfaceSafelyAsync(
        IPAddress localAddress,
        string searchTarget,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SearchOnInterfaceAsync(localAddress, searchTarget, cancellationToken);
        }
        catch (SocketException ex)
        {
            writeLog($"SSDP interface {localAddress} failed: {ex.Message}");
            return [];
        }
    }

    public Task<string> GetDescriptionAsync(
        Uri location,
        CancellationToken cancellationToken = default) =>
        httpClient.GetStringAsync(location, cancellationToken);

    private async Task<IReadOnlyList<SsdpAdvertisement>> SearchOnInterfaceAsync(
        IPAddress localAddress,
        string searchTarget,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(localAddress, 0));

        var target = new IPEndPoint(IPAddress.Parse(MulticastAddress), Port);
        var request = Encoding.ASCII.GetBytes(
            $"M-SEARCH * HTTP/1.1\r\n" +
            $"HOST: {MulticastAddress}:{Port}\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 3\r\n" +
            $"ST: {searchTarget}\r\n\r\n");
        await udp.SendAsync(request, target, cancellationToken);
        writeLog($"SSDP M-SEARCH sent from {localAddress} to {MulticastAddress}:{Port}");

        var advertisements = new List<SsdpAdvertisement>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReceiveWindow);
        try
        {
            while (true)
            {
                var response = await udp.ReceiveAsync(timeout.Token);
                if (SsdpResponseParser.TryParse(response.Buffer, out var advertisement))
                {
                    advertisements.Add(advertisement);
                    writeLog(
                        $"SSDP response: ST={FormatIdentity(advertisement.SearchTarget)}; " +
                        $"USN={FormatIdentity(advertisement.UniqueServiceName)}; " +
                        $"LOCATION={advertisement.Location}; " +
                        $"SERVER={FormatIdentity(advertisement.Server)}");
                }
                else
                {
                    writeLog("SSDP response rejected: missing or invalid LOCATION");
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return advertisements;
    }

    private static IReadOnlyList<IPAddress> GetUsableIpv4Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(networkInterface =>
                networkInterface.OperationalStatus == OperationalStatus.Up
                && networkInterface.NetworkInterfaceType is not NetworkInterfaceType.Loopback
                and not NetworkInterfaceType.Tunnel)
            .SelectMany(networkInterface =>
            {
                try
                {
                    return networkInterface.GetIPProperties().UnicastAddresses
                        .Select(address => address.Address)
                        .Where(address => address.AddressFamily == AddressFamily.InterNetwork);
                }
                catch (NetworkInformationException)
                {
                    return [];
                }
            })
            .Distinct()
            .ToList();

    private static string FormatIdentity(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "(missing)" : value;
}

public static class SsdpResponseParser
{
    public static bool TryParse(
        byte[] response,
        out SsdpAdvertisement advertisement)
    {
        advertisement = null!;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Encoding.ASCII.GetString(response)
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
                continue;

            headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        if (!headers.TryGetValue("LOCATION", out var locationText)
            || !Uri.TryCreate(locationText, UriKind.Absolute, out var location)
            || (location.Scheme != Uri.UriSchemeHttp && location.Scheme != Uri.UriSchemeHttps))
            return false;

        headers.TryGetValue("USN", out var uniqueServiceName);
        headers.TryGetValue("CACHE-CONTROL", out var cacheControl);
        headers.TryGetValue("ST", out var searchTarget);
        headers.TryGetValue("SERVER", out var server);
        advertisement = new SsdpAdvertisement(
            location,
            uniqueServiceName,
            ParseMaxAge(cacheControl),
            searchTarget,
            server);
        return true;
    }

    private static TimeSpan? ParseMaxAge(string? cacheControl)
    {
        if (cacheControl is null)
            return null;

        var maxAgePart = cacheControl
            .Split(',', StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
            .FirstOrDefault(parts => parts.Length == 2
                && parts[0].Equals("max-age", StringComparison.OrdinalIgnoreCase));
        return maxAgePart is not null
            && int.TryParse(maxAgePart[1], out var seconds)
            && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }
}

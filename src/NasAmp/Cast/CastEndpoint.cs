using System.Net;

namespace NasAmp.Cast;

public sealed record CastEndpoint
{
    public CastEndpoint(string host, int port)
        : this(host, ParseAddress(host), port)
    {
    }

    public CastEndpoint(
        string mdnsHost,
        IReadOnlyList<IPAddress> addresses,
        int port,
        string? deviceId = null)
    {
        if (string.IsNullOrWhiteSpace(mdnsHost))
            throw new ArgumentException("A Cast mDNS host is required.", nameof(mdnsHost));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        MdnsHost = mdnsHost;
        Addresses = addresses.Distinct().ToList().AsReadOnly();
        Port = port;
        DeviceId = deviceId;
    }

    public string MdnsHost { get; }
    public IReadOnlyList<IPAddress> Addresses { get; }
    public int Port { get; }
    public string? DeviceId { get; }
    public string Host => MdnsHost;

    public IReadOnlyList<IPAddress> ConnectionAddresses =>
        Addresses
            .OrderBy(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1)
            .ToList()
            .AsReadOnly();

    public static CastEndpoint FromDiscovery(
        string? hostname,
        IReadOnlyList<IPAddress> addresses,
        int port,
        string? deviceId = null)
    {
        var mdnsHost = hostname ?? addresses.FirstOrDefault()?.ToString()
            ?? throw new ArgumentException("A Cast host or address is required.", nameof(hostname));
        return new(mdnsHost, addresses, port, deviceId);
    }

    private static IReadOnlyList<IPAddress> ParseAddress(string host) =>
        IPAddress.TryParse(host, out var address) ? [address] : [];
}

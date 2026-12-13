using System.Net;
using System.Net.Sockets;
using System.Text;
using NasAmp.Upnp;

namespace NasAmp.Discovery;

public sealed class SsdpMediaServerDiscovery(HttpClient httpClient) : IMediaServerDiscovery
{
    private const string Search = "M-SEARCH * HTTP/1.1\r\n" +
        "HOST: 239.255.255.250:1900\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 3\r\n" +
        "ST: urn:schemas-upnp-org:device:MediaServer:1\r\n\r\n";

    public async Task<IReadOnlyList<MediaServer>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        var request = Encoding.ASCII.GetBytes(Search);
        await udp.SendAsync(request, target, cancellationToken);

        var locations = new HashSet<Uri>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            while (true)
            {
                var response = await udp.ReceiveAsync(timeout.Token);
                var text = Encoding.UTF8.GetString(response.Buffer);
                foreach (var line in text.Split('\n'))
                {
                    var separator = line.IndexOf(':');
                    if (separator > 0 && line[..separator].Trim().Equals("LOCATION", StringComparison.OrdinalIgnoreCase)
                        && Uri.TryCreate(line[(separator + 1)..].Trim(), UriKind.Absolute, out var location)
                        && (location.Scheme == Uri.UriSchemeHttp || location.Scheme == Uri.UriSchemeHttps))
                        locations.Add(location);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        var descriptions = await Task.WhenAll(locations.Select(location => LoadServerAsync(location, cancellationToken)));
        return descriptions.OfType<MediaServer>().OrderBy(server => server.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private async Task<MediaServer?> LoadServerAsync(Uri location, CancellationToken cancellationToken)
    {
        try
        {
            var xml = await httpClient.GetStringAsync(location, cancellationToken);
            return DeviceDescription.Parse(xml, location);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or UriFormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}

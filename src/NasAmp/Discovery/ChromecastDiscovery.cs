using System.Net;
using Haukcode.Mdns;
using NasAmp.Cast;
using NasAmp.Media;
using NasAmp.Playback;

namespace NasAmp.Discovery;

public sealed record ChromecastServiceAdvertisement(
    string InstanceName,
    string? Hostname,
    IReadOnlyList<IPAddress> Addresses,
    int Port,
    IReadOnlyDictionary<string, string> Properties);

public interface IChromecastDiscoveryTransport : IDisposable
{
    event Action<ChromecastServiceAdvertisement>? ServiceFound;
    event Action<ChromecastServiceAdvertisement>? ServiceLost;

    void Start();
}

public sealed class MdnsChromecastDiscoveryTransport : IChromecastDiscoveryTransport
{
    public const string ServiceType = "_googlecast._tcp";

    private readonly MdnsBrowser browser;

    public MdnsChromecastDiscoveryTransport()
    {
        browser = new MdnsBrowser(ServiceType, true);
        browser.ServiceFound += OnServiceFound;
        browser.ServiceLost += OnServiceLost;
    }

    public event Action<ChromecastServiceAdvertisement>? ServiceFound;
    public event Action<ChromecastServiceAdvertisement>? ServiceLost;

    public void Start() => browser.Start();

    public void Dispose()
    {
        browser.ServiceFound -= OnServiceFound;
        browser.ServiceLost -= OnServiceLost;
        browser.Dispose();
    }

    private void OnServiceFound(ServiceProfile service) =>
        ServiceFound?.Invoke(ToAdvertisement(service));

    private void OnServiceLost(ServiceProfile service) =>
        ServiceLost?.Invoke(ToAdvertisement(service));

    private static ChromecastServiceAdvertisement ToAdvertisement(ServiceProfile service) =>
        new(
            service.InstanceName,
            service.Hostname,
            service.Addresses.Count > 0
                ? service.Addresses
                : service.Address is null ? [] : [service.Address],
            service.Port,
            service.Properties);
}

public sealed class ChromecastDiscovery(
    IChromecastDiscoveryTransport transport,
    PlaybackTargetCatalog catalog,
    Action<string>? log = null,
    ICastTransportFactory? castTransportFactory = null,
    ILocalMediaServer? mediaServer = null,
    ICastLocalAddressSelector? addressSelector = null) : IDisposable
{
    private readonly Dictionary<string, ChromecastServiceAdvertisement> known = new(
        StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> instanceIds = new(
        StringComparer.OrdinalIgnoreCase);
    private readonly Action<string> writeLog = log ?? (_ => { });
    private readonly ICastTransportFactory? castTransportFactory = castTransportFactory;
    private readonly ILocalMediaServer? mediaServer = mediaServer;
    private readonly ICastLocalAddressSelector? addressSelector = addressSelector;
    private bool started;

    public void Start()
    {
        if (started)
            return;

        started = true;
        transport.ServiceFound += OnServiceFound;
        transport.ServiceLost += OnServiceLost;
        writeLog($"Chromecast mDNS browsing started: {MdnsChromecastDiscoveryTransport.ServiceType}.local");
        transport.Start();
    }

    public void Dispose()
    {
        if (!started)
        {
            transport.Dispose();
            return;
        }

        transport.ServiceFound -= OnServiceFound;
        transport.ServiceLost -= OnServiceLost;
        transport.Dispose();
        started = false;
    }

    private void OnServiceFound(ChromecastServiceAdvertisement service)
    {
        writeLog($"Chromecast service found: {service.InstanceName}");
        if (service.Port <= 0
            || (service.Addresses.Count == 0 && string.IsNullOrWhiteSpace(service.Hostname)))
        {
            writeLog($"Chromecast resolution failure: {service.InstanceName}; missing host, address, or port");
            return;
        }

        writeLog(
            $"Chromecast service resolved: instance={service.InstanceName}; " +
            $"host={FormatValue(service.Hostname)}; ip={FormatAddresses(service)}; port={service.Port}");
        var target = CreateTarget(service);
        if (target is null)
            return;

        var id = target.Value.Id;
        instanceIds[service.InstanceName] = id;
        writeLog(
            $"Chromecast metadata: friendlyName={target.Value.DisplayName}; " +
            $"model={FormatValue(Format(service, "md"))}; deviceId={id}");
        if (known.TryGetValue(id, out var previous))
        {
            if (AreEquivalent(previous, service))
            {
                writeLog($"Chromecast duplicate response ignored: {target.Value.DisplayName} ({id})");
                WriteSummary();
                return;
            }

            known[id] = service;
            catalog.RegisterOrUpdate(new PlaybackTargetInfo(
                id,
                target.Value.DisplayName,
                CreatePlaybackTarget(target.Value.DisplayName, service)));
            writeLog($"Chromecast target updated: {target.Value.DisplayName} ({id})");
            WriteSummary();
            return;
        }

        known[id] = service;
        catalog.RegisterOrUpdate(new PlaybackTargetInfo(
            id,
            target.Value.DisplayName,
            CreatePlaybackTarget(target.Value.DisplayName, service)));
        writeLog(
            $"Chromecast target added: {target.Value.DisplayName}; " +
            $"model={Format(service, "md")}; deviceId={id}; " +
            $"host={FormatValue(service.Hostname)}; " +
            $"ip={FormatAddresses(service)}; port={service.Port}");
        WriteSummary();
    }

    private void OnServiceLost(ChromecastServiceAdvertisement service)
    {
        var id = instanceIds.Remove(service.InstanceName, out var mappedId)
            ? mappedId
            : GetStableId(service);
        if (!known.Remove(id))
            return;

        catalog.Remove(id);
        writeLog($"Chromecast target removed or expired: {id}");
        WriteSummary();
    }

    private static (string Id, string DisplayName)? CreateTarget(
        ChromecastServiceAdvertisement service)
    {
        var id = GetStableId(service);
        var displayName = Format(service, "fn");
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = service.InstanceName.Trim();
        if (string.IsNullOrWhiteSpace(displayName))
            return null;

        return (id, displayName);
    }

    private ChromecastPlaybackTarget CreatePlaybackTarget(
        string displayName,
        ChromecastServiceAdvertisement service) =>
        new(
            GetStableDeviceIdentifier(service),
            displayName,
            Format(service, "md"),
            service.Hostname,
            service.Addresses,
            service.Port,
            castTransportFactory,
            writeLog,
            mediaServer,
            addressSelector);

    private static string GetStableId(ChromecastServiceAdvertisement service)
    {
        return $"cast:{GetStableDeviceIdentifier(service).ToLowerInvariant()}";
    }

    private static string GetStableDeviceIdentifier(ChromecastServiceAdvertisement service)
    {
        var deviceId = GetProperty(service.Properties, "id");
        return string.IsNullOrWhiteSpace(deviceId)
            ? service.InstanceName.Trim()
            : deviceId.Trim();
    }

    private static bool AreEquivalent(
        ChromecastServiceAdvertisement first,
        ChromecastServiceAdvertisement second) =>
        string.Equals(first.Hostname, second.Hostname, StringComparison.OrdinalIgnoreCase)
        && first.Port == second.Port
        && first.Addresses.SequenceEqual(second.Addresses)
        && first.Properties.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(second.Properties.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase));

    private static string? Format(
        ChromecastServiceAdvertisement service,
        string property) =>
        GetProperty(service.Properties, property);

    private static string? GetProperty(
        IReadOnlyDictionary<string, string> properties,
        string key) =>
        properties.FirstOrDefault(item =>
            string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static string FormatValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "(missing)" : value;

    private static string FormatAddresses(ChromecastServiceAdvertisement service) =>
        service.Addresses.Count == 0
            ? "(missing)"
            : string.Join(",", service.Addresses);

    private void WriteSummary() =>
        writeLog($"Chromecast discovery summary: active Cast targets={known.Count}");
}

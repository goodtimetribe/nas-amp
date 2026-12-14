using System.Net;
using System.Net.Sockets;
using System.Xml;
using NasAmp.Playback;
using NasAmp.Upnp;

namespace NasAmp.Discovery;

public sealed class SsdpMediaRendererDiscovery(
    ISsdpDiscoveryTransport transport,
    PlaybackTargetCatalog catalog,
    Action<string>? log = null)
{
    public const string SearchTarget = "ssdp:all";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private readonly HashSet<string> discoveredTargetIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string> writeLog = log ?? (_ => { });

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (true)
            {
                await Task.Delay(RefreshInterval, cancellationToken);
                await RefreshAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SsdpAdvertisement> advertisements;
        try
        {
            advertisements = await transport.SearchAsync(SearchTarget, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writeLog($"SSDP search failed: {ex.Message}");
            return;
        }

        writeLog($"SSDP advertisements to inspect: {advertisements.Count}");
        var locationGroups = advertisements
            .GroupBy(advertisement => NormalizeLocation(advertisement.Location), StringComparer.OrdinalIgnoreCase)
            .ToList();
        writeLog($"Unique LOCATIONs: {locationGroups.Count}");
        var discovered = new Dictionary<string, MediaRendererDescription>(StringComparer.OrdinalIgnoreCase);
        var descriptionsFetched = 0;
        var nonRendererDevices = 0;
        var descriptionFailures = 0;
        foreach (var locationGroup in locationGroups)
        {
            var advertisement = locationGroup.First();
            var identities = string.Join(
                " | ",
                locationGroup.Select(item =>
                    $"ST={FormatIdentity(item.SearchTarget)}; " +
                    $"USN={FormatIdentity(item.UniqueServiceName)}; " +
                    $"SERVER={FormatIdentity(item.Server)}")
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            writeLog($"SSDP LOCATION identity: {advertisement.Location}; {identities}");
            try
            {
                writeLog($"Device-description fetch started: {advertisement.Location}");
                var xml = await transport.GetDescriptionAsync(advertisement.Location, cancellationToken);
                writeLog($"Device-description fetch succeeded: {advertisement.Location}");
                descriptionsFetched++;
                if (DeviceDescription.TryParseMediaRenderer(
                    xml,
                    advertisement.Location,
                    out var renderer,
                    out var rejectionReason))
                {
                    discovered.TryAdd(renderer.Id, renderer);
                    writeLog($"MediaRenderer accepted: {renderer.FriendlyName} ({renderer.Id})");
                }
                else
                {
                    nonRendererDevices++;
                    var inspection = DeviceDescription.Inspect(xml);
                    writeLog(
                        $"MediaRenderer rejected at {advertisement.Location}: {rejectionReason}; " +
                        $"friendlyName={FormatIdentity(inspection.RootFriendlyName)}; " +
                        $"manufacturer={FormatIdentity(inspection.Manufacturer)}; " +
                        $"modelName={FormatIdentity(inspection.ModelName)}; " +
                        $"deviceTypes=[{string.Join(", ", inspection.DeviceTypes)}]; " +
                        $"serviceTypes=[{string.Join(", ", inspection.ServiceTypes)}]");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                or XmlException or UriFormatException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                descriptionFailures++;
                writeLog($"Device-description fetch or parse failed at {advertisement.Location}: {ex.Message}");
            }
        }

        foreach (var renderer in discovered.Values)
        {
            if (catalog.Available.Any(target =>
                    string.Equals(target.Id, renderer.Id, StringComparison.OrdinalIgnoreCase)))
            {
                writeLog($"MediaRenderer already registered: {renderer.FriendlyName} ({renderer.Id})");
                continue;
            }

            catalog.Register(new PlaybackTargetInfo(
                renderer.Id,
                renderer.FriendlyName,
                new UnavailablePlaybackTarget()));
            writeLog($"Renderer added to PlaybackTargetCatalog: {renderer.FriendlyName} ({renderer.Id})");
        }

        foreach (var previousId in discoveredTargetIds
            .Where(id => !discovered.ContainsKey(id))
            .ToList())
        {
            catalog.Remove(previousId);
            discoveredTargetIds.Remove(previousId);
            writeLog($"Renderer removed during reconciliation: {previousId}");
        }

        foreach (var renderer in discovered.Values)
            discoveredTargetIds.Add(renderer.Id);

        writeLog($"MediaRenderers accepted: {discovered.Count}");
        writeLog($"Non-renderer devices ignored: {nonRendererDevices}");
        writeLog($"Description failures: {descriptionFailures}");
        writeLog($"PlaybackTargetCatalog target count after reconciliation: {catalog.Available.Count}");
        writeLog(
            $"Discovery summary: SSDP responses received: {advertisements.Count}; " +
            $"Unique LOCATIONs: {locationGroups.Count}; " +
            $"Descriptions fetched successfully: {descriptionsFetched}; " +
            $"MediaRenderers accepted: {discovered.Count}; " +
            $"Non-renderer devices ignored: {nonRendererDevices}; " +
            $"Description failures: {descriptionFailures}; " +
            $"PlaybackTargetCatalog target count: {catalog.Available.Count}");
    }

    private static string NormalizeLocation(Uri location)
    {
        var builder = new UriBuilder(location)
        {
            Scheme = location.Scheme.ToLowerInvariant(),
            Host = location.Host.ToLowerInvariant()
        };
        return builder.Uri.AbsoluteUri;
    }

    private static string FormatIdentity(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "(missing)" : value;
}

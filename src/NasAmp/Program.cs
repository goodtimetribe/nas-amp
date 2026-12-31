using NasAmp.Discovery;
using NasAmp.Cast;
using NasAmp.Media;
using NasAmp.Playback;
using NasAmp.Settings;
using NasAmp.UI;
using NasAmp.Upnp;
using Spectre.Console;

using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
var discoveryLogPath = Path.Combine(Environment.CurrentDirectory, "discovery.log");
using var discoveryLogger = new DiscoveryFileLogger(discoveryLogPath);
AnsiConsole.MarkupLine($"[grey]Discovery log: {Markup.Escape(discoveryLogPath)}[/]");
Action<string> logDiscovery = message =>
{
    discoveryLogger.Write(message);
};
var localTarget = new LocalPlaybackTargetFactory().Create();
using var localPlayer = localTarget.Target;
var playbackTargets = new PlaybackTargetCatalog([localTarget]);
var rendererDiscovery = new SsdpMediaRendererDiscovery(
    new UdpSsdpDiscoveryTransport(httpClient, logDiscovery),
    playbackTargets,
    logDiscovery);
await rendererDiscovery.RefreshAsync();
var castTransportFactory = new CastTlsTransportFactory(logDiscovery);
await using var localMediaServer = new LocalMediaServer(httpClient, logDiscovery);
var castAddressSelector = new RouteCastLocalAddressSelector();
using var chromecastTransport = new MdnsChromecastDiscoveryTransport();
using var chromecastDiscovery = new ChromecastDiscovery(
    chromecastTransport,
    playbackTargets,
    logDiscovery,
    castTransportFactory,
    localMediaServer,
    castAddressSelector);
chromecastDiscovery.Start();
using var rendererDiscoveryCancellation = new CancellationTokenSource();
var rendererDiscoveryTask = rendererDiscovery.RunAsync(rendererDiscoveryCancellation.Token);
try
{
    var app = new MusicBrowser(new SsdpMediaServerDiscovery(httpClient),
        new ContentDirectoryClient(httpClient),
        playbackTargets,
        new SelectedServerStore(),
        new AppSettingsStore(),
        logDiscovery);
    await app.RunAsync();
}
finally
{
    rendererDiscoveryCancellation.Cancel();
    await rendererDiscoveryTask;
}

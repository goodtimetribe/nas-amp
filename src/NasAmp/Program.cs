using NasAmp.Discovery;
using NasAmp.Playback;
using NasAmp.Settings;
using NasAmp.UI;
using NasAmp.Upnp;
using Spectre.Console;

if (!OperatingSystem.IsWindows())
{
    AnsiConsole.MarkupLine("[red]NasAmp requires Windows for audio playback.[/]");
    return;
}

using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
using var player = new WindowsAudioPlayer();
var app = new MusicBrowser(new SsdpMediaServerDiscovery(httpClient),
    new ContentDirectoryClient(httpClient), player, new SelectedServerStore(), new AppSettingsStore());
await app.RunAsync();

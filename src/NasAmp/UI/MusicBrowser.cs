using NasAmp.Discovery;
using NasAmp.Media;
using NasAmp.Playback;
using NasAmp.Upnp;
using Spectre.Console;

namespace NasAmp.UI;

public sealed class MusicBrowser(IMediaServerDiscovery discovery, IContentDirectoryClient content, IAudioPlayer player)
{
    public async Task RunAsync()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            AnsiConsole.MarkupLine("[red]NasAmp requires an interactive console.[/]");
            return;
        }

        try
        {
            AnsiConsole.MarkupLine("Searching for UPnP MediaServers...");
            var servers = await discovery.DiscoverAsync();
            if (servers.Count == 0)
            {
                AnsiConsole.MarkupLine("[yellow]No MediaServers found. Check the network and firewall, then try again.[/]");
                return;
            }

            var server = servers.Count == 1 ? servers[0] : AnsiConsole.Prompt(
                new SelectionPrompt<MediaServer>().Title("Select Media Server:")
                    .UseConverter(item => Markup.Escape($"{item.Name} ({item.DescriptionUrl.Host})"))
                    .AddChoices(servers));
            await BrowseAsync(server);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException
            or System.Xml.XmlException or InvalidDataException or TaskCanceledException)
        {
            AnsiConsole.MarkupLine($"[red]Unable to browse the media server: {Markup.Escape(ex.Message)}[/]");
        }
    }

    private async Task BrowseAsync(MediaServer server)
    {
        var path = new Stack<MediaContainer>();
        path.Push(new MediaContainer("0", server.Name));
        while (path.Count > 0)
        {
            var current = path.Peek();
            var entries = await content.BrowseAsync(server, current.Id);
            var choices = entries.Select(entry => new Choice(entry.Title, entry)).ToList();
            choices.Add(new Choice(path.Count == 1 ? "Exit" : "Back", null));
            var selected = AnsiConsole.Prompt(new SelectionPrompt<Choice>()
                .Title(Markup.Escape(current.Title))
                .PageSize(15)
                .UseConverter(choice => Markup.Escape(choice.Entry is MediaContainer ? $"[+] {choice.Label}" : choice.Label))
                .AddChoices(choices));

            switch (selected.Entry)
            {
                case MediaContainer container:
                    path.Push(container);
                    break;
                case AudioTrack track:
                    await PlayAsync(track);
                    break;
                default:
                    path.Pop();
                    break;
            }
        }
    }

    private async Task PlayAsync(AudioTrack track)
    {
        try
        {
            AnsiConsole.MarkupLine($"Playing: {Markup.Escape(track.Title)}");
            await player.PlayAsync(track.ResourceUrl);
            AnsiConsole.MarkupLine("Press any key to stop and return to browsing.");
            while (!player.Completion.IsCompleted && !Console.KeyAvailable)
                await Task.Delay(100);
            if (Console.KeyAvailable)
                Console.ReadKey(intercept: true);
            else
                await player.Completion;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Playback failed: {Markup.Escape(ex.Message)}[/]");
        }
        finally
        {
            player.Stop();
        }
    }

    private sealed record Choice(string Label, MediaEntry? Entry);
}

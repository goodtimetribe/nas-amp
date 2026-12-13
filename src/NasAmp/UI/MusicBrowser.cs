using NasAmp.Discovery;
using NasAmp.Media;
using NasAmp.Playback;
using NasAmp.Settings;
using NasAmp.Upnp;
using Spectre.Console;

namespace NasAmp.UI;

public sealed class MusicBrowser(
    IMediaServerDiscovery discovery,
    IContentDirectoryClient content,
    IAudioPlayer player,
    SelectedServerStore serverStore,
    AppSettingsStore settingsStore)
{
    private const int MaxPlaybackAttempts = 3;
    private AppSettings settings = new();
    private PlaybackSession? playbackSession;
    private Task? playbackTask;

    public async Task RunAsync()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            AnsiConsole.MarkupLine("[red]NasAmp requires an interactive console.[/]");
            return;
        }

        try
        {
            settings = await settingsStore.LoadAsync();
            settings.Volume = Math.Clamp(settings.Volume, 0f, 1f);
            ApplyVolume();

            AnsiConsole.MarkupLine("Searching for UPnP MediaServers...");
            var savedServer = await serverStore.LoadAsync();
            var servers = await discovery.DiscoverAsync();
            if (servers.Count == 0)
            {
                if (settings.AutoResume && settings.LastTrack is not null && savedServer is not null)
                {
                    AnsiConsole.MarkupLine("[yellow]Discovery found no servers; trying the last saved MediaServer for auto-resume.[/]");
                    await serverStore.SaveAsync(savedServer);
                    await ResumeLastTrackAsync(savedServer);
                    await BrowseAsync(savedServer);
                    return;
                }

                AnsiConsole.MarkupLine("[yellow]No MediaServers found. Check the network and firewall, then try again.[/]");
                return;
            }

            var server = await SelectServerAsync(servers, savedServer);
            await serverStore.SaveAsync(server);
            if (settings.AutoResume && settings.LastTrack is not null && savedServer is not null)
                await ResumeLastTrackAsync(server);

            await BrowseAsync(server);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException
            or System.Xml.XmlException or System.Text.Json.JsonException or InvalidDataException
            or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            AnsiConsole.MarkupLine($"[red]Unable to browse the media server: {Markup.Escape(ex.Message)}[/]");
        }
        finally
        {
            await StopPlaybackAsync();
        }
    }

    private async Task ResumeLastTrackAsync(MediaServer server)
    {
        if (settings.LastTrack is not { } savedTrack)
            return;

        var track = new AudioTrack(
            "resume",
            savedTrack.Title,
            savedTrack.ResourceUrl,
            savedTrack.Artist,
            savedTrack.Album);
        var position = TimeSpan.FromSeconds(Math.Max(0, settings.LastPositionSeconds));
        await StartPlaybackAsync([track], 0, position);
    }

    private async Task<MediaServer> SelectServerAsync(
        IReadOnlyList<MediaServer> servers,
        MediaServer? savedServer)
    {
        var currentServer = FindMatchingServer(servers, savedServer);
        if (settings.AutoResume && settings.LastTrack is not null && savedServer is not null)
            return currentServer ?? savedServer;

        var options = await GetServerOptionsAsync(servers);
        if (currentServer is not null
            && AnsiConsole.Confirm(
                $"Use saved MediaServer [bold]{Markup.Escape(currentServer.Name)}[/] ({Markup.Escape(currentServer.DescriptionUrl.Host)})? [grey](Q/Esc: quit)[/]",
                true))
        {
            return currentServer;
        }

        if (options.Count == 1)
            return options[0].Server;

        return AnsiConsole.Prompt(
            new SelectionPrompt<ServerOption>()
                .Title("Select Media Server: [grey](Q/Esc: quit)[/]")
                .UseConverter(FormatServerOption)
                .AddChoices(options))
            .Server;
    }

    private async Task<IReadOnlyList<ServerOption>> GetServerOptionsAsync(
        IReadOnlyList<MediaServer> servers)
    {
        var options = await Task.WhenAll(servers.Select(async server =>
            new ServerOption(server, await TryGetRootItemCountAsync(server))));
        return options;
    }

    private async Task<int?> TryGetRootItemCountAsync(MediaServer server)
    {
        try
        {
            return (await content.BrowseAsync(server, "0")).Count;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException
            or System.Xml.XmlException or InvalidDataException or TaskCanceledException)
        {
            return null;
        }
    }

    private static string FormatServerOption(ServerOption option)
    {
        var count = option.ItemCount is { } value ? $"{value} items" : "item count unavailable";
        return Markup.Escape($"{option.Server.Name} ({option.Server.DescriptionUrl.Host}) - {count}");
    }

    private static MediaServer? FindMatchingServer(
        IReadOnlyList<MediaServer> servers,
        MediaServer? savedServer)
    {
        if (savedServer is null)
            return null;

        return servers.FirstOrDefault(server =>
            UriEquals(server.DescriptionUrl, savedServer.DescriptionUrl))
            ?? servers.FirstOrDefault(server =>
                UriEquals(server.ControlUrl, savedServer.ControlUrl))
            ?? FindUniqueServerByName(servers, savedServer.Name);
    }

    private static bool UriEquals(Uri left, Uri right) =>
        string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

    private static MediaServer? FindUniqueServerByName(
        IReadOnlyList<MediaServer> servers,
        string savedName)
    {
        var matches = servers
            .Where(server => string.Equals(server.Name, savedName, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private async Task BrowseAsync(MediaServer server)
    {
        var path = new Stack<MediaContainer>();
        path.Push(new MediaContainer("0", server.Name));
        while (path.Count > 0)
        {
            var current = path.Peek();
            var entries = await content.BrowseAsync(server, current.Id);
            var audioTracks = entries.OfType<AudioTrack>().ToList();
            var choices = entries
                .Select(entry => new Choice(entry.Title, entry))
                .ToList();

            if (audioTracks.Count > 0)
                choices.Insert(0, new Choice($"Play all tracks ({audioTracks.Count})", null, ChoiceAction.PlayAll));

            if (path.Count == 1)
            {
                choices.Add(new Choice("Search", null, ChoiceAction.Search));
                choices.Add(new Choice("Settings", null, ChoiceAction.Settings));
            }

            AddPlaybackChoices(choices);
            choices.Add(new Choice(path.Count == 1 ? "Exit" : "Back", null, ChoiceAction.Back));
            choices.Add(new Choice("Quit", null, ChoiceAction.Quit));
            var selected = AnsiConsole.Prompt(new SelectionPrompt<Choice>()
                .Title($"{Markup.Escape(current.Title)} [grey](Q/Esc: quit)[/]")
                .PageSize(15)
                .UseConverter(choice => choice.Action switch
                {
                    ChoiceAction.PlayAll => Markup.Escape(choice.Label),
                    ChoiceAction.Search or ChoiceAction.Settings or ChoiceAction.NowPlaying
                        or ChoiceAction.PauseResume or ChoiceAction.Next or ChoiceAction.Previous
                        or ChoiceAction.StopPlayback or ChoiceAction.SeekBackward or ChoiceAction.SeekForward
                        or ChoiceAction.VolumeUp or ChoiceAction.VolumeDown or ChoiceAction.Mute
                        or ChoiceAction.Back or ChoiceAction.Quit =>
                        Markup.Escape(choice.Label),
                    _ => Markup.Escape(choice.Entry is MediaContainer ? $"[+] {choice.Label}" : FormatTrack(choice.Entry))
                })
                .AddChoices(choices));

            switch (selected.Action)
            {
                case ChoiceAction.PlayAll:
                    await StartPlaybackAsync(audioTracks, 0);
                    break;
                case ChoiceAction.Search:
                    if (await SearchAsync(server))
                        return;
                    break;
                case ChoiceAction.Settings:
                    if (await ShowSettingsAsync())
                        return;
                    break;
                case ChoiceAction.Entry when selected.Entry is MediaContainer container:
                    path.Push(container);
                    break;
                case ChoiceAction.Entry when selected.Entry is AudioTrack track:
                    var index = audioTracks.FindIndex(item => item == track);
                    await StartPlaybackAsync(audioTracks, index);
                    break;
                case ChoiceAction.NowPlaying:
                    ShowNowPlaying();
                    break;
                case ChoiceAction.PauseResume:
                    TogglePause();
                    break;
                case ChoiceAction.Next:
                    RequestPlaybackAction(PlaybackAction.Next);
                    break;
                case ChoiceAction.Previous:
                    RequestPlaybackAction(PlaybackAction.Previous);
                    break;
                case ChoiceAction.StopPlayback:
                    RequestPlaybackAction(PlaybackAction.Stop);
                    break;
                case ChoiceAction.SeekBackward:
                    player.Seek(player.CurrentTime - TimeSpan.FromSeconds(10));
                    break;
                case ChoiceAction.SeekForward:
                    player.Seek(player.CurrentTime + TimeSpan.FromSeconds(10));
                    break;
                case ChoiceAction.VolumeUp:
                    await AdjustVolumeAsync(0.05f);
                    break;
                case ChoiceAction.VolumeDown:
                    await AdjustVolumeAsync(-0.05f);
                    break;
                case ChoiceAction.Mute:
                    settings.Muted = !settings.Muted;
                    ApplyVolume();
                    await settingsStore.SaveAsync(settings);
                    break;
                case ChoiceAction.Back:
                    path.Pop();
                    break;
                case ChoiceAction.Quit:
                    return;
            }
        }
    }

    private async Task<bool> SearchAsync(MediaServer server)
    {
        var term = AnsiConsole.Ask<string>("Search title, artist, or album [grey](Q/Esc: quit)[/]:").Trim();
        if (term.Length == 0)
            return false;

        AnsiConsole.MarkupLine("[grey]Searching the media library...[/]");
        List<AudioTrack> matches;
        try
        {
            matches = (await content.SearchAsync(server, term))
                .OfType<AudioTrack>()
                .ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException
            or System.Xml.XmlException or InvalidDataException or IOException or TaskCanceledException)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Server-side search is unavailable ({Markup.Escape(GetErrorMessage(ex))}); scanning folders instead.[/]");
            matches = await SearchRecursivelyAsync(server, term);
        }

        if (matches.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No matching tracks found.[/]");
            return false;
        }

        var choices = matches
            .Select(track => new Choice(FormatTrack(track), track))
            .Append(new Choice("Quit", null, ChoiceAction.Quit))
            .ToList();
        var selected = AnsiConsole.Prompt(new SelectionPrompt<Choice>()
            .Title($"Matches for [bold]{Markup.Escape(term)}[/] [grey](Q/Esc: quit)[/]:")
            .PageSize(15)
            .UseConverter(choice => Markup.Escape(choice.Label))
            .AddChoices(choices));
        if (selected.Action == ChoiceAction.Quit)
            return true;

        var selectedTrack = (AudioTrack)selected.Entry!;
        await StartPlaybackAsync(matches, matches.FindIndex(track => track == selectedTrack));
        return false;
    }

    private async Task<List<AudioTrack>> SearchRecursivelyAsync(MediaServer server, string term)
    {
        var matches = new List<AudioTrack>();
        var skippedContainers = new List<string>();
        await SearchContainerAsync(server, "0", server.Name, term, matches, [], skippedContainers);
        if (skippedContainers.Count > 0)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Search skipped {skippedContainers.Count} folder(s) that could not be browsed.[/]");
        }

        return matches;
    }

    private async Task SearchContainerAsync(
        MediaServer server,
        string containerId,
        string containerTitle,
        string term,
        List<AudioTrack> matches,
        HashSet<string> visited,
        List<string> skippedContainers)
    {
        if (!visited.Add(containerId))
            return;

        IReadOnlyList<MediaEntry> entries;
        try
        {
            entries = await BrowseForSearchAsync(server, containerId);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException
            or System.Xml.XmlException or InvalidDataException or IOException or TaskCanceledException)
        {
            skippedContainers.Add(containerTitle);
            AnsiConsole.MarkupLine(
                $"[yellow]Skipping {Markup.Escape(containerTitle)}: {Markup.Escape(GetErrorMessage(ex))}[/]");
            return;
        }

        foreach (var track in entries.OfType<AudioTrack>())
        {
            if (ContainsSearchTerm(track, term))
                matches.Add(track);
        }

        foreach (var container in entries.OfType<MediaContainer>())
            await SearchContainerAsync(
                server,
                container.Id,
                container.Title,
                term,
                matches,
                visited,
                skippedContainers);
    }

    private async Task<IReadOnlyList<MediaEntry>> BrowseForSearchAsync(
        MediaServer server,
        string containerId)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                return await content.BrowseAsync(server, containerId);
            }
            catch (Exception ex) when (attempt == 1
                && (ex is HttpRequestException or IOException or TaskCanceledException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }

        return await content.BrowseAsync(server, containerId);
    }

    private static string GetErrorMessage(Exception exception) =>
        exception.InnerException is null
            ? exception.Message
            : $"{exception.Message} ({exception.InnerException.Message})";

    private static bool ContainsSearchTerm(AudioTrack track, string term) =>
        new[] { track.Title, track.Artist, track.Album }
            .Where(value => value is not null)
            .Any(value => value!.Contains(term, StringComparison.OrdinalIgnoreCase));

    private async Task<bool> ShowSettingsAsync()
    {
        var selected = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title("Settings [grey](Q/Esc: quit)[/]")
            .AddChoices(
                $"Auto-resume playback: {(settings.AutoResume ? "On" : "Off")}",
                "Configure keyboard shortcuts",
                "Back",
                "Quit"));

        if (selected is "Back")
            return false;
        if (selected is "Quit")
            return true;

        if (selected == "Configure keyboard shortcuts")
        {
            await ConfigureShortcutsAsync();
            return false;
        }

        settings.AutoResume = !settings.AutoResume;
        await settingsStore.SaveAsync(settings);
        AnsiConsole.MarkupLine($"Auto-resume playback is now {(settings.AutoResume ? "[green]on[/]" : "[yellow]off[/]")}.");
        return false;
    }

    private async Task ConfigureShortcutsAsync()
    {
        AnsiConsole.MarkupLine("[grey]Press one key for each action. Each key must be unique.[/]");
        var used = new HashSet<ConsoleKey>();
        settings.Shortcuts.PauseResume = ReadShortcut("Pause/resume", used);
        settings.Shortcuts.SeekBackward = ReadShortcut("Seek backward", used);
        settings.Shortcuts.SeekForward = ReadShortcut("Seek forward", used);
        settings.Shortcuts.VolumeUp = ReadShortcut("Volume up", used);
        settings.Shortcuts.VolumeDown = ReadShortcut("Volume down", used);
        settings.Shortcuts.Mute = ReadShortcut("Mute", used);
        settings.Shortcuts.Next = ReadShortcut("Next track", used);
        settings.Shortcuts.Previous = ReadShortcut("Previous track", used);
        settings.Shortcuts.Stop = ReadShortcut("Stop", used);
        await settingsStore.SaveAsync(settings);
        AnsiConsole.MarkupLine("[green]Keyboard shortcuts saved.[/]");
    }

    private static ConsoleKey ReadShortcut(string action, HashSet<ConsoleKey> used)
    {
        while (true)
        {
            AnsiConsole.Markup($"Press a key for [bold]{Markup.Escape(action)}[/]: ");
            var key = Console.ReadKey(intercept: true).Key;
            AnsiConsole.WriteLine();
            if (used.Add(key))
                return key;

            AnsiConsole.MarkupLine("[yellow]That key is already assigned. Choose another.[/]");
        }
    }

    private async Task StartPlaybackAsync(
        IReadOnlyList<AudioTrack> queue,
        int startIndex,
        TimeSpan? resumePosition = null)
    {
        if (queue.Count == 0 || startIndex < 0 || startIndex >= queue.Count)
            return;

        await StopPlaybackAsync();
        var session = new PlaybackSession(queue.ToList(), startIndex);
        playbackSession = session;
        playbackTask = RunPlaybackAsync(session, resumePosition);
        await Task.Yield();
    }

    private async Task RunPlaybackAsync(PlaybackSession session, TimeSpan? resumePosition)
    {
        var index = session.CurrentIndex;
        while (index >= 0 && index < session.Queue.Count)
        {
            session.CurrentIndex = index;
            var action = await PlayWithRetryAsync(
                session,
                session.Queue[index],
                index,
                session.Queue.Count,
                resumePosition);
            resumePosition = null;
            switch (action)
            {
                case PlaybackAction.Next:
                case PlaybackAction.Completed:
                    index++;
                    break;
                case PlaybackAction.Previous:
                    index = Math.Max(0, index - 1);
                    break;
                default:
                    return;
            }

            session.RequestedAction = PlaybackAction.Completed;
        }
    }

    private async Task<PlaybackAction> PlayWithRetryAsync(
        PlaybackSession session,
        AudioTrack track,
        int queueIndex,
        int queueCount,
        TimeSpan? resumePosition)
    {
        for (var attempt = 1; attempt <= MaxPlaybackAttempts; attempt++)
        {
            try
            {
                return await PlayTrackAsync(session, track, queueIndex, queueCount, resumePosition);
            }
            catch (Exception ex) when (attempt < MaxPlaybackAttempts && !session.IsStopping)
            {
                player.Stop();
                AnsiConsole.MarkupLine(
                    $"[yellow]Playback interrupted: {Markup.Escape(GetErrorMessage(ex))} Retrying ({attempt + 1}/{MaxPlaybackAttempts})...[/]");
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
            catch (Exception ex) when (!session.IsStopping)
            {
                AnsiConsole.MarkupLine($"[red]Playback failed: {Markup.Escape(GetErrorMessage(ex))}[/]");
                return PlaybackAction.Stop;
            }
        }

        return PlaybackAction.Stop;
    }

    private async Task<PlaybackAction> PlayTrackAsync(
        PlaybackSession session,
        AudioTrack track,
        int queueIndex,
        int queueCount,
        TimeSpan? resumePosition)
    {
        var started = false;
        var completedNormally = false;
        try
        {
            AnsiConsole.MarkupLine($"Playing: {Markup.Escape(FormatTrack(track))}");
            await player.PlayAsync(track.ResourceUrl);
            started = true;
            ApplyVolume();
            if (resumePosition is { } position && position > TimeSpan.Zero)
                player.Seek(position);

            var lastSavedAt = DateTime.UtcNow;
            while (!player.Completion.IsCompleted)
            {
                if (DateTime.UtcNow - lastSavedAt >= TimeSpan.FromSeconds(5))
                {
                    SaveLastTrack(track);
                    await settingsStore.SaveAsync(settings);
                    lastSavedAt = DateTime.UtcNow;
                }

                await Task.Delay(100);
            }

            var action = session.RequestedAction;
            if (action == PlaybackAction.Completed)
            {
                await player.Completion;
                completedNormally = true;
            }

            return action;
        }
        finally
        {
            if (started)
            {
                if (completedNormally)
                {
                    settings.LastTrack = null;
                    settings.LastPositionSeconds = 0;
                }
                else
                {
                    SaveLastTrack(track);
                }

                await settingsStore.SaveAsync(settings);
            }

            player.Stop();
        }
    }

    private async Task StopPlaybackAsync()
    {
        var session = playbackSession;
        var task = playbackTask;
        if (session is null || task is null)
            return;

        session.RequestedAction = PlaybackAction.Stop;
        player.Stop();
        try
        {
            await task;
        }
        finally
        {
            playbackSession = null;
            playbackTask = null;
        }
    }

    private void RequestPlaybackAction(PlaybackAction action)
    {
        if (playbackSession is null || playbackTask?.IsCompleted != false)
            return;

        playbackSession.RequestedAction = action;
        player.Stop();
    }

    private void TogglePause()
    {
        if (player.State == AudioPlaybackState.Paused)
            player.Resume();
        else if (player.State == AudioPlaybackState.Playing)
            player.Pause();
    }

    private void AddPlaybackChoices(List<Choice> choices)
    {
        if (playbackSession is null || playbackTask?.IsCompleted != false)
            return;

        choices.Insert(0, new Choice("Now playing", null, ChoiceAction.NowPlaying));
        choices.Insert(1, new Choice(
            player.State == AudioPlaybackState.Paused ? "Resume" : "Pause",
            null,
            ChoiceAction.PauseResume));
        choices.Insert(2, new Choice("Next track", null, ChoiceAction.Next));
        choices.Insert(3, new Choice("Previous track", null, ChoiceAction.Previous));
        choices.Insert(4, new Choice("Stop playback", null, ChoiceAction.StopPlayback));
        choices.Insert(5, new Choice("Seek back 10 seconds", null, ChoiceAction.SeekBackward));
        choices.Insert(6, new Choice("Seek forward 10 seconds", null, ChoiceAction.SeekForward));
        choices.Insert(7, new Choice("Volume up", null, ChoiceAction.VolumeUp));
        choices.Insert(8, new Choice("Volume down", null, ChoiceAction.VolumeDown));
        choices.Insert(9, new Choice(settings.Muted ? "Unmute" : "Mute", null, ChoiceAction.Mute));
    }

    private async Task AdjustVolumeAsync(float delta)
    {
        settings.Muted = false;
        settings.Volume = Math.Clamp(settings.Volume + delta, 0f, 1f);
        ApplyVolume();
        await settingsStore.SaveAsync(settings);
    }

    private void ShowNowPlaying()
    {
        if (playbackSession is null)
            return;

        var track = playbackSession.Queue[playbackSession.CurrentIndex];
        AnsiConsole.Write(CreatePlaybackDisplay(
            track,
            playbackSession.CurrentIndex,
            playbackSession.Queue.Count));
    }

    private void ApplyVolume() =>
        player.Volume = settings.Muted ? 0f : Math.Clamp(settings.Volume, 0f, 1f);

    private void SaveLastTrack(AudioTrack track)
    {
        settings.LastTrack = new SavedTrack(track.Title, track.ResourceUrl, track.Artist, track.Album);
        settings.LastPositionSeconds = Math.Max(0, player.CurrentTime.TotalSeconds);
    }

    private Table CreatePlaybackDisplay(AudioTrack track, int queueIndex, int queueCount)
    {
        var metadata = string.Join(" - ", new[] { track.Artist, track.Album }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var elapsed = FormatTime(player.CurrentTime);
        var duration = player.TotalTime is { } total ? FormatTime(total) : "live";
        var status = player.State switch
        {
            AudioPlaybackState.Paused => "Paused",
            AudioPlaybackState.Playing => "Playing",
            _ => "Stopped"
        };
        var volume = settings.Muted ? "muted" : $"{player.Volume:P0}";
        var queue = queueCount > 1 ? $"  Track {queueIndex + 1}/{queueCount}" : string.Empty;

        return new Table()
            .NoBorder()
            .AddColumn("")
            .AddRow($"[bold]{Markup.Escape(track.Title)}[/]")
            .AddRow(Markup.Escape(metadata))
            .AddRow($"{status}  {elapsed} / {duration}  Volume: {volume}{queue}")
            .AddRow("[grey]Space: pause/resume   Left/Right: seek 10s   Up/Down: volume   M: mute   N/P: next/previous   Q/Esc: stop[/]");
    }

    private static string FormatTrack(MediaEntry? entry)
    {
        if (entry is not AudioTrack track)
            return entry?.Title ?? string.Empty;

        var metadata = string.Join(" - ", new[] { track.Artist, track.Album }.Where(value => !string.IsNullOrWhiteSpace(value)));
        return string.IsNullOrEmpty(metadata) ? track.Title : $"{track.Title} - {metadata}";
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");

    private enum ChoiceAction
    {
        Entry,
        PlayAll,
        Search,
        Settings,
        NowPlaying,
        PauseResume,
        Next,
        Previous,
        StopPlayback,
        SeekBackward,
        SeekForward,
        VolumeUp,
        VolumeDown,
        Mute,
        Back,
        Quit
    }

    private enum PlaybackAction
    {
        Completed,
        Next,
        Previous,
        Stop
    }

    private sealed record Choice(
        string Label,
        MediaEntry? Entry,
        ChoiceAction Action = ChoiceAction.Entry);

    private sealed record ServerOption(MediaServer Server, int? ItemCount);

    private sealed class PlaybackSession(List<AudioTrack> queue, int currentIndex)
    {
        public IReadOnlyList<AudioTrack> Queue { get; } = queue;
        public int CurrentIndex { get; set; } = currentIndex;
        public PlaybackAction RequestedAction { get; set; } = PlaybackAction.Completed;
        public bool IsStopping => RequestedAction == PlaybackAction.Stop;
    }
}

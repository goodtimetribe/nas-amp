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
    PlaybackTargetCatalog playbackTargets,
    SelectedServerStore serverStore,
    AppSettingsStore settingsStore,
    Action<string>? log = null)
{
    private const int MaxPlaybackAttempts = 3;
    private const int BackMenuResult = -1;
    private const int QuitMenuResult = -2;
    private AppSettings settings = new();
    private readonly PlaybackQueue playbackQueue = new();
    private readonly Action<string> writeLog = log ?? (_ => { });
    private IPlaybackTarget CurrentTarget => playbackTargets.CurrentTarget;
    private PlaybackSession? playbackSession;
    private Task? playbackTask;
    private string? pendingNotice;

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
            if (server is null)
                return;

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

    private async Task<MediaServer?> SelectServerAsync(
        IReadOnlyList<MediaServer> servers,
        MediaServer? savedServer)
    {
        var currentServer = FindMatchingServer(servers, savedServer);
        if (settings.AutoResume && settings.LastTrack is not null && savedServer is not null)
            return currentServer ?? savedServer;

        var options = await GetServerOptionsAsync(servers);
        if (currentServer is not null)
        {
            var savedOption = options.FirstOrDefault(option => option.Server == currentServer);
            var choice = await PromptMenuAsync(
                "Select Media Server",
                [
                    $"Use saved server: {FormatServerOption(savedOption ?? new ServerOption(currentServer, null))}",
                    "Select a different server",
                    "Quit"
                ],
                value => value);
            if (choice is BackMenuResult or QuitMenuResult or 2)
                return null;
            if (choice == 0)
                return currentServer;
        }

        if (options.Count == 1)
            return options[0].Server;

        var selected = await PromptMenuAsync("Select Media Server", options, FormatServerOption);
        return selected >= 0 ? options[selected].Server : null;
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
        return $"{option.Server.Name} ({option.Server.DescriptionUrl.Host}) - {count}";
    }

    private async Task<int> PromptMenuAsync<T>(
        string title,
        IReadOnlyList<T> choices,
        Func<T, string> formatter)
    {
        if (choices.Count == 0)
            return QuitMenuResult;

        var selected = 0;
        var layout = RenderMenu(title, choices, formatter, selected);
        var lastStatusUpdate = DateTime.UtcNow;
        while (true)
        {
            if (IsPlaybackActive() && DateTime.UtcNow - lastStatusUpdate >= TimeSpan.FromSeconds(1))
            {
                UpdatePlaybackStatus(layout);
                lastStatusUpdate = DateTime.UtcNow;
            }

            if (!Console.KeyAvailable)
            {
                await Task.Delay(IsPlaybackActive() ? 100 : 250);
                continue;
            }

            var key = Console.ReadKey(intercept: true).Key;
            switch (key)
            {
                case ConsoleKey.UpArrow:
                case ConsoleKey.K:
                    selected = (selected - 1 + choices.Count) % choices.Count;
                    layout = RenderMenu(title, choices, formatter, selected);
                    break;
                case ConsoleKey.DownArrow:
                case ConsoleKey.J:
                    selected = (selected + 1) % choices.Count;
                    layout = RenderMenu(title, choices, formatter, selected);
                    break;
                case ConsoleKey.Enter:
                    return selected;
                case ConsoleKey.Backspace:
                    return BackMenuResult;
                case ConsoleKey.Escape:
                case ConsoleKey.Q:
                    return QuitMenuResult;
                case ConsoleKey.H:
                    ShowHelp();
                    layout = RenderMenu(title, choices, formatter, selected);
                    break;
                default:
                    await HandlePlaybackKeyAsync(key);
                    UpdatePlaybackStatus(layout);
                    break;
            }
        }
    }

    private MenuLayout RenderMenu<T>(
        string title,
        IReadOnlyList<T> choices,
        Func<T, string> formatter,
        int selected)
    {
        AnsiConsole.Clear();
        AnsiConsole.Write(new Rule(
            $"[bold aqua]NasAmp[/] [grey]/[/] [bold]{Markup.Escape(title)}[/]")
            .LeftJustified()
            .RuleStyle("grey"));
        AnsiConsole.MarkupLine(
            $"[grey]{choices.Count} item{(choices.Count == 1 ? string.Empty : "s")}  |  " +
            $"Target: {Markup.Escape(playbackTargets.Current.DisplayName)}[/]");
        var page = MenuPage.Create(choices.Count, selected, GetMenuPageSize());

        for (var index = page.Start; index < page.End; index++)
        {
            var label = Markup.Escape(formatter(choices[index]));
            if (index == selected)
                AnsiConsole.MarkupLine($"[bold aqua]> {label}[/]");
            else
                AnsiConsole.MarkupLine($"[grey]  {label}[/]");
        }

        var notice = pendingNotice;
        pendingNotice = null;
        AnsiConsole.MarkupLine(notice is null
            ? "[grey] [/]"
            : $"[green]  {Markup.Escape(notice)}[/]");
        var trackRow = Console.CursorTop;
        var trackLine = GetPlaybackTrackLine();
        AnsiConsole.MarkupLine($"[aqua]{Markup.Escape(trackLine)}[/]");
        var footerRow = Console.CursorTop;
        AnsiConsole.MarkupLine(
            $"[grey]{Markup.Escape(GetPlaybackFooterLine(page.Number, page.Count))}[/]");
        return new MenuLayout(trackRow, footerRow, trackLine);
    }

    private void UpdatePlaybackStatus(MenuLayout layout)
    {
        var cursorRow = Console.CursorTop;
        var trackLine = GetPlaybackTrackLine();
        if (!string.Equals(trackLine, layout.TrackLine, StringComparison.Ordinal))
        {
            WritePlainLine(layout.TrackRow, trackLine);
            layout.TrackLine = trackLine;
        }

        WritePlainLine(layout.FooterRow, GetPlaybackFooterLine());
        Console.SetCursorPosition(0, Math.Min(cursorRow, Console.BufferHeight - 1));
    }

    private void WritePlainLine(int row, string value)
    {
        if (row < 0 || row >= Console.BufferHeight)
            return;

        var width = Math.Max(1, Console.WindowWidth - 1);
        var text = value.Length > width ? value[..width] : value.PadRight(width);
        Console.SetCursorPosition(0, row);
        Console.Write(text);
    }

    private bool IsPlaybackActive() =>
        playbackSession is not null && playbackTask?.IsCompleted == false;

    private static int GetMenuPageSize() =>
        MenuPage.RecommendSize(Console.WindowHeight);

    private string GetPlaybackTrackLine()
    {
        if (!IsPlaybackActive() || playbackQueue.Current is null)
            return string.Empty;

        return $"NOW PLAYING  {FormatTrack(playbackQueue.Current)}";
    }

    private string GetPlaybackFooterLine(int? page = null, int? pageCount = null)
    {
        var duration = CurrentTarget.TotalTime is { } total ? FormatTime(total) : "live";
        var status = CurrentTarget.State == AudioPlaybackState.Paused ? "Paused" : "Playing";
        var volume = IsTargetMuted() ? "muted" : $"{GetTargetVolume():P0}";
        var playback = IsPlaybackActive()
            ? $"{status}  {FormatTime(CurrentTarget.CurrentTime)} / {duration}  Volume: {volume}"
            : $"Volume: {volume}";
        var paging = page is { } current && pageCount is > 1
            ? $"   Page {current}/{pageCount}"
            : string.Empty;
        var queue = playbackQueue.Upcoming.Count > 0
            ? $"   Queue: {playbackQueue.Upcoming.Count}"
            : string.Empty;
        return $"{playback}   Target: {playbackTargets.Current.DisplayName}{queue}{paging}   " +
            "j/k: move   Enter: select   h: help   q: quit";
    }

    private sealed class MenuLayout(int trackRow, int footerRow, string trackLine)
    {
        public int TrackRow { get; } = trackRow;
        public int FooterRow { get; } = footerRow;
        public string TrackLine { get; set; } = trackLine;
    }

    private void ShowHelp()
    {
        AnsiConsole.Clear();
        AnsiConsole.Write(new Rule("[bold aqua]NasAmp controls[/]")
            .LeftJustified()
            .RuleStyle("grey"));
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn(new TableColumn("[aqua]Key[/]").NoWrap())
            .AddColumn("[aqua]Action[/]");
        table.AddRow("j/k or arrows", "Move through a menu");
        table.AddRow("Enter / Backspace", "Select / go back");
        table.AddRow("h / q or Esc", "Help / quit");
        table.AddRow(FormatKey(settings.Shortcuts.PauseResume), "Pause or resume");
        table.AddRow(
            $"{FormatKey(settings.Shortcuts.Previous)} / {FormatKey(settings.Shortcuts.Next)}",
            "Previous / next track");
        table.AddRow(
            $"{FormatKey(settings.Shortcuts.SeekBackward)} / {FormatKey(settings.Shortcuts.SeekForward)}",
            "Seek backward / forward");
        table.AddRow(
            $"{FormatKey(settings.Shortcuts.VolumeDown)} / {FormatKey(settings.Shortcuts.VolumeUp)}",
            "Lower / raise volume");
        table.AddRow(FormatKey(settings.Shortcuts.Mute), "Mute or unmute");
        table.AddRow(FormatKey(settings.Shortcuts.Stop), "Stop playback");
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine(
            "[grey]Queue, search, destination, and auto-resume settings are available from the root menu.[/]");
        AnsiConsole.MarkupLine("[grey]Press any key to return.[/]");
        Console.ReadKey(intercept: true);
    }

    private static string FormatKey(ConsoleKey key) => key switch
    {
        ConsoleKey.OemMinus => "-",
        ConsoleKey.OemPlus => "=",
        ConsoleKey.Spacebar => "Space",
        ConsoleKey.LeftArrow => "Left",
        ConsoleKey.RightArrow => "Right",
        ConsoleKey.UpArrow => "Up",
        ConsoleKey.DownArrow => "Down",
        _ => key.ToString()
    };

    private async Task<bool> HandlePlaybackKeyAsync(ConsoleKey key)
    {
        var shortcuts = settings.Shortcuts;
        if (key == shortcuts.PauseResume)
        {
            await TogglePauseAsync();
            return true;
        }

        if (key == shortcuts.Next)
        {
            if (IsPlaybackActive())
                await RequestPlaybackActionAsync(PlaybackAction.Next);
            else
                await StartNextQueuedTrackAsync();
            return true;
        }

        if (playbackSession is null || playbackTask?.IsCompleted != false)
            return false;

        if (key == shortcuts.Previous)
        {
            await RequestPlaybackActionAsync(PlaybackAction.Previous);
            return true;
        }

        if (key == shortcuts.Stop)
        {
            await RequestPlaybackActionAsync(PlaybackAction.Stop);
            return true;
        }

        if (key == shortcuts.SeekBackward)
        {
            await SeekAsync(CurrentTarget.CurrentTime - TimeSpan.FromSeconds(10));
            return true;
        }

        if (key == shortcuts.SeekForward)
        {
            await SeekAsync(CurrentTarget.CurrentTime + TimeSpan.FromSeconds(10));
            return true;
        }

        if (key == shortcuts.VolumeDown)
        {
            await AdjustVolumeAsync(-0.05f);
            return true;
        }

        if (key == shortcuts.VolumeUp)
        {
            await AdjustVolumeAsync(0.05f);
            return true;
        }

        if (key == shortcuts.Mute)
        {
            var muted = !IsTargetMuted();
            if (CurrentTarget is IAsyncPlaybackTargetVolume asyncVolume)
            {
                await RunAsyncControlAsync(
                    cancellationToken => asyncVolume.SetMutedAsync(muted, cancellationToken));
                settings.Muted = asyncVolume.ReceiverMuted ?? muted;
            }
            else
            {
                settings.Muted = muted;
                ApplyVolume();
            }
            await settingsStore.SaveAsync(settings);
            return true;
        }

        return false;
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
            {
                choices.Insert(0, new Choice($"Play all tracks ({audioTracks.Count})", null, ChoiceAction.PlayAll));
                choices.Insert(1, new Choice($"Shuffle all tracks ({audioTracks.Count})", null, ChoiceAction.PlayAllShuffled));
                choices.Insert(2, new Choice($"Add all tracks to queue ({audioTracks.Count})", null, ChoiceAction.AddAllToQueue));
            }

            if (path.Count == 1)
            {
                choices.Add(new Choice(
                    $"Playback target: {playbackTargets.Current.DisplayName}",
                    null,
                    ChoiceAction.PlaybackTarget));
                choices.Add(new Choice("Queue", null, ChoiceAction.Queue));
                choices.Add(new Choice("Search", null, ChoiceAction.Search));
                choices.Add(new Choice("Settings", null, ChoiceAction.Settings));
            }

            choices.Add(new Choice("Quit", null, ChoiceAction.Quit));
            var selectedIndex = await PromptMenuAsync(
                current.Title,
                choices,
                FormatChoice);
            if (selectedIndex == QuitMenuResult)
                return;
            if (selectedIndex == BackMenuResult)
            {
                path.Pop();
                continue;
            }
            var selectedValue = selectedIndex;
            var selected = choices[selectedValue];

            switch (selected.Action)
            {
                case ChoiceAction.PlayAll:
                    await StartPlaybackAsync(audioTracks, 0);
                    break;
                case ChoiceAction.PlayAllShuffled:
                    var shuffledTracks = audioTracks.ToList();
                    Shuffle(shuffledTracks);
                    await StartPlaybackAsync(shuffledTracks, 0);
                    break;
                case ChoiceAction.AddAllToQueue:
                    playbackQueue.AddRange(audioTracks);
                    pendingNotice = $"Added {audioTracks.Count} track(s) to the queue.";
                    break;
                case ChoiceAction.Queue:
                    if (await ShowQueueAsync())
                        return;
                    break;
                case ChoiceAction.PlaybackTarget:
                    if (await ShowPlaybackTargetsAsync())
                        return;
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
                    var action = await PromptTrackActionAsync(track);
                    if (action == TrackAction.Play)
                    {
                        var index = audioTracks.FindIndex(item => item == track);
                        await StartPlaybackAsync(audioTracks, index);
                    }
                    else if (action == TrackAction.Add)
                    {
                        playbackQueue.Add(track);
                        pendingNotice = "Added track to the queue.";
                    }
                    else if (action == TrackAction.InsertNext)
                    {
                        playbackQueue.InsertNext(track);
                        pendingNotice = "Inserted track next.";
                    }
                    else if (action == TrackAction.Quit)
                    {
                        return;
                    }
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
        var selectedIndex = await PromptMenuAsync($"Matches for {term}", choices, FormatChoice);
        if (selectedIndex == QuitMenuResult)
            return true;
        if (selectedIndex == BackMenuResult)
            return false;
        var selectedValue = selectedIndex;
        var selected = choices[selectedValue];
        if (selected.Action == ChoiceAction.Quit)
            return true;

        var selectedTrack = (AudioTrack)selected.Entry!;
        var action = await PromptTrackActionAsync(selectedTrack);
        if (action == TrackAction.Play)
            await StartPlaybackAsync(matches, matches.FindIndex(track => track == selectedTrack));
        else if (action == TrackAction.Add)
            playbackQueue.Add(selectedTrack);
        else if (action == TrackAction.InsertNext)
            playbackQueue.InsertNext(selectedTrack);
        else if (action == TrackAction.Quit)
            return true;
        return false;
    }

    private async Task<TrackAction> PromptTrackActionAsync(AudioTrack track)
    {
        var choices = new[]
        {
            "Play now",
            "Add to queue",
            "Insert next",
            "Back"
        };
        var selected = await PromptMenuAsync(FormatTrack(track), choices, value => value);
        return selected switch
        {
            0 => TrackAction.Play,
            1 => TrackAction.Add,
            2 => TrackAction.InsertNext,
            QuitMenuResult => TrackAction.Quit,
            _ => TrackAction.Back
        };
    }

    private async Task<bool> ShowQueueAsync()
    {
        while (true)
        {
            var choices = playbackQueue.Upcoming
                .Select((track, index) => new QueueChoice($"{index + 1}. {FormatTrack(track)}", index))
                .ToList();
            choices.Add(new QueueChoice("Next", null, QueueAction.Next));
            choices.Add(new QueueChoice("Clear queue", null, QueueAction.Clear));
            choices.Add(new QueueChoice("Back", null, QueueAction.Back));

            var title = playbackQueue.Current is { } current
                ? $"Queue (Now playing: {FormatTrack(current)})"
                : "Queue (Nothing playing)";
            var selected = await PromptMenuAsync(title, choices, choice => choice.Label);
            if (selected is QuitMenuResult or BackMenuResult)
                return selected == QuitMenuResult;

            var choice = choices[selected];
            if (choice.Action == QueueAction.Next)
            {
                await StartNextQueuedTrackAsync();
            }
            else if (choice.Action == QueueAction.Clear)
            {
                playbackQueue.Clear();
                pendingNotice = "Queue cleared.";
            }
            else if (choice.Action == QueueAction.Back)
            {
                return false;
            }
            else if (choice.Index is { } index)
            {
                if (await ShowQueueItemActionsAsync(index))
                    return true;
            }
        }
    }

    private async Task<bool> ShowPlaybackTargetsAsync()
    {
        var choices = playbackTargets.Available
            .Select(target => new TargetChoice(
                target.Id == playbackTargets.Current.Id
                    ? $"{target.DisplayName} (selected)"
                    : target.DisplayName,
                target.Id,
                TargetChoiceAction.Select))
            .Append(new TargetChoice("Test connection/status", null, TargetChoiceAction.TestConnection))
            .Append(new TargetChoice(
                "Ensure Default Media Receiver session",
                null,
                TargetChoiceAction.EnsureSession))
            .Append(new TargetChoice("Back", null))
            .ToList();
        var selected = await PromptMenuAsync(
            "Playback destinations",
            choices,
            choice => choice.Label);
        if (selected == QuitMenuResult)
            return true;
        if (selected == BackMenuResult)
            return false;

        var target = choices[selected];
        if (target.Action == TargetChoiceAction.TestConnection)
        {
            await RunTargetDiagnosticAsync(ensureSession: false);
            return false;
        }

        if (target.Action == TargetChoiceAction.EnsureSession)
        {
            await RunTargetDiagnosticAsync(ensureSession: true);
            return false;
        }

        if (target.Id is null)
            return false;

        if (!string.Equals(target.Id, playbackTargets.Current.Id, StringComparison.OrdinalIgnoreCase))
        {
            if (IsPlaybackActive())
                await StopPlaybackAsync();

            playbackTargets.Select(target.Id);
            ApplyVolume();
        }

        return false;
    }

    private async Task RunTargetDiagnosticAsync(bool ensureSession)
    {
        var choices = playbackTargets.Available
            .Where(target => target.Target is IPlaybackTargetDiagnostics)
            .Select(target => new TargetChoice(target.DisplayName, target.Id))
            .Append(new TargetChoice("Back", null))
            .ToList();
        if (choices.Count == 1)
        {
            AnsiConsole.MarkupLine("[yellow]No playback targets support this diagnostic.[/]");
            Console.ReadKey(intercept: true);
            return;
        }

        var selected = await PromptMenuAsync(
            ensureSession ? "Ensure receiver session" : "Test connection/status",
            choices,
            choice => choice.Label);
        if (selected is QuitMenuResult or BackMenuResult)
            return;

        var target = choices[selected];
        if (target.Id is null
            || playbackTargets.Available.FirstOrDefault(item => item.Id == target.Id)?.Target
                is not IPlaybackTargetDiagnostics diagnostics)
            return;

        var result = ensureSession
            ? await diagnostics.EnsureSessionAsync()
            : await diagnostics.TestConnectionAsync();
        AnsiConsole.Clear();
        AnsiConsole.MarkupLine(
            $"[bold]{(ensureSession ? "Ensure receiver session" : "Test connection/status")}[/]");
        var color = result.Succeeded ? "green" : "red";
        AnsiConsole.MarkupLine($"[{color}]{Markup.Escape(result.Message)}[/]");
        AnsiConsole.MarkupLine("[grey]Press any key to return.[/]");
        Console.ReadKey(intercept: true);
    }

    private async Task<bool> ShowQueueItemActionsAsync(int index)
    {
        if (index < 0 || index >= playbackQueue.Upcoming.Count)
            return false;

        var track = playbackQueue.Upcoming[index];
        var choices = new[]
        {
            "Remove",
            "Move up",
            "Move down",
            "Back"
        };
        var selected = await PromptMenuAsync($"{index + 1}. {FormatTrack(track)}", choices, value => value);
        if (selected == QuitMenuResult)
            return true;

        switch (selected)
        {
            case 0:
                playbackQueue.Remove(track);
                break;
            case 1 when index > 0:
                playbackQueue.Move(track, -1);
                break;
            case 2 when index < playbackQueue.Upcoming.Count - 1:
                playbackQueue.Move(track, 1);
                break;
        }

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
        var choices = new[]
        {
            $"Auto-resume playback: {(settings.AutoResume ? "On" : "Off")}",
            "Configure keyboard shortcuts",
            "Quit"
        };
        var selectedIndex = await PromptMenuAsync("Settings", choices, value => value);
        if (selectedIndex == QuitMenuResult)
            return true;
        if (selectedIndex == BackMenuResult)
            return false;
        var selectedValue = selectedIndex;
        var selected = choices[selectedValue];

        if (selected is "Quit")
            return true;

        if (selected == "Configure keyboard shortcuts")
        {
            await ConfigureShortcutsAsync();
            return false;
        }

        settings.AutoResume = !settings.AutoResume;
        await settingsStore.SaveAsync(settings);
        pendingNotice = $"Auto-resume playback is now {(settings.AutoResume ? "on" : "off")}.";
        return false;
    }

    private async Task ConfigureShortcutsAsync()
    {
        AnsiConsole.MarkupLine("[grey]Press one key for each action. Each key must be unique.[/]");
        var used = new HashSet<ConsoleKey>
        {
            ConsoleKey.Enter,
            ConsoleKey.Backspace,
            ConsoleKey.Escape,
            ConsoleKey.H,
            ConsoleKey.J,
            ConsoleKey.K,
            ConsoleKey.Q,
            ConsoleKey.UpArrow,
            ConsoleKey.DownArrow
        };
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
        IReadOnlyList<AudioTrack> tracks,
        int startIndex,
        TimeSpan? resumePosition = null)
    {
        if (tracks.Count == 0 || startIndex < 0 || startIndex >= tracks.Count)
            return;

        await StopPlaybackAsync();
        playbackQueue.SetCurrent(tracks[startIndex], tracks.Skip(startIndex + 1));
        await StartCurrentPlaybackAsync(resumePosition);
    }

    private async Task StartNextQueuedTrackAsync()
    {
        if (IsPlaybackActive())
            return;

        if (playbackQueue.AdvanceNext() is null)
            return;

        await StartCurrentPlaybackAsync();
    }

    private async Task StartCurrentPlaybackAsync(TimeSpan? resumePosition = null)
    {
        if (playbackQueue.Current is null)
            return;

        var session = new PlaybackSession(CurrentTarget);
        playbackSession = session;
        playbackTask = RunPlaybackAsync(session, resumePosition);
        await Task.Yield();
    }

    private async Task RunPlaybackAsync(PlaybackSession session, TimeSpan? resumePosition)
    {
        while (playbackQueue.Current is { } track)
        {
            var target = session.Target;
            var action = await PlayWithRetryAsync(
                session,
                track,
                resumePosition);
            resumePosition = null;
            switch (action)
            {
                case PlaybackAction.Next:
                case PlaybackAction.Completed:
                    if (target is ChromecastPlaybackTarget castTargetForClaim)
                    {
                        writeLog(
                            $"Cast queue advancement claimed: " +
                            $"generation={castTargetForClaim.PlaybackGeneration}; " +
                            $"currentIndex={playbackQueue.CurrentIndex}");
                    }
                    var previousTrack = playbackQueue.Current;
                    var nextTrack = playbackQueue.AdvanceNext();
                    if (nextTrack is null)
                    {
                        if (action == PlaybackAction.Completed)
                        {
                            if (target is ChromecastPlaybackTarget castTarget)
                            {
                                writeLog(
                                    $"Cast queue finished: " +
                                    $"finalIndex={playbackQueue.CurrentIndex}; " +
                                    $"target={castTarget.FriendlyName}");
                                AnsiConsole.MarkupLine(
                                    $"[grey]Queue finished on {Markup.Escape(castTarget.FriendlyName)}[/]");
                            }

                            if (target is IAsyncPlaybackTargetControls asyncTarget)
                                await RunAsyncControlAsync(asyncTarget.StopAsync);
                            else
                                target.Stop();
                        }
                        return;
                    }
                    if (target is ChromecastPlaybackTarget)
                    {
                        writeLog(
                            $"Cast queue advancing: from={FormatTrack(previousTrack)}; " +
                            $"to={FormatTrack(nextTrack)}; " +
                            $"newIndex={playbackQueue.CurrentIndex}");
                    }
                    break;
                case PlaybackAction.Previous:
                    if (playbackQueue.MovePrevious() is null)
                        return;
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
        TimeSpan? resumePosition)
    {
        for (var attempt = 1; attempt <= MaxPlaybackAttempts; attempt++)
        {
            try
            {
                return await PlayTrackAsync(session, track, resumePosition);
            }
            catch (NotSupportedException ex) when (!session.IsStopping)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]Playback unavailable: {Markup.Escape(GetErrorMessage(ex))}[/]");
                return PlaybackAction.Stop;
            }
            catch (Exception ex) when (attempt < MaxPlaybackAttempts && !session.IsStopping)
            {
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
        TimeSpan? resumePosition)
    {
        var target = session.Target;
        var started = false;
        var completedNormally = false;
        try
        {
            var actionText = target is ChromecastPlaybackTarget castTarget
                ? $"Casting to {castTarget.FriendlyName}:"
                : "Playing:";
            AnsiConsole.MarkupLine(
                $"{actionText} {Markup.Escape(FormatTrack(track))}");
            await target.PlayAsync(track);
            started = true;
            await ApplyVolumeAsync();
            if (resumePosition is { } position && position > TimeSpan.Zero)
                target.Seek(position);

            var lastSavedAt = DateTime.UtcNow;
            while (!target.Completion.IsCompleted)
            {
                if (DateTime.UtcNow - lastSavedAt >= TimeSpan.FromSeconds(5))
                {
                    SaveLastTrack(track, target);
                    await settingsStore.SaveAsync(settings);
                    lastSavedAt = DateTime.UtcNow;
                }

                await Task.Delay(100);
            }

            var action = session.RequestedAction;
            if (action == PlaybackAction.Completed)
            {
                await target.Completion;
                completedNormally = target is not IPlaybackCompletionInfo completionInfo
                    || completionInfo.CompletedNaturally;
                if (!completedNormally)
                    action = PlaybackAction.Stop;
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
                    SaveLastTrack(track, target);
                }

                await settingsStore.SaveAsync(settings);
            }

            if (!session.TargetStopRequested && !completedNormally)
                target.Stop();
        }
    }

    private async Task StopPlaybackAsync()
    {
        var session = playbackSession;
        var task = playbackTask;
        if (session is null || task is null)
            return;

        session.RequestedAction = PlaybackAction.Stop;
        session.TargetStopRequested = true;
        if (session.Target is IAsyncPlaybackTargetControls asyncTarget)
            await RunAsyncControlAsync(asyncTarget.StopAsync);
        else
            session.Target.Stop();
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

    private async Task RequestPlaybackActionAsync(PlaybackAction action)
    {
        if (playbackSession is null || playbackTask?.IsCompleted != false)
            return;

        playbackSession.RequestedAction = action;
        playbackSession.TargetStopRequested = true;
        if (playbackSession.Target is IAsyncPlaybackTargetControls asyncTarget)
            await RunAsyncControlAsync(asyncTarget.StopAsync);
        else
            playbackSession.Target.Stop();
    }

    private async Task TogglePauseAsync()
    {
        if (CurrentTarget is IAsyncPlaybackTargetControls asyncTarget)
        {
            if (CurrentTarget.State == AudioPlaybackState.Paused)
                await RunAsyncControlAsync(asyncTarget.ResumeAsync);
            else if (CurrentTarget.State == AudioPlaybackState.Playing)
                await RunAsyncControlAsync(asyncTarget.PauseAsync);
            return;
        }

        TryTargetAction(() =>
        {
            if (CurrentTarget.State == AudioPlaybackState.Paused)
                CurrentTarget.Resume();
            else if (CurrentTarget.State == AudioPlaybackState.Playing)
                CurrentTarget.Pause();
        });
    }

    private async Task SeekAsync(TimeSpan position)
    {
        if (CurrentTarget is IAsyncPlaybackTargetControls asyncTarget)
        {
            await RunAsyncControlAsync(
                cancellationToken => asyncTarget.SeekAsync(position, cancellationToken));
            return;
        }

        TryTargetAction(() => CurrentTarget.Seek(position));
    }

    private async Task RunAsyncControlAsync(
        Func<CancellationToken, Task> control,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await control(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
            or TimeoutException or InvalidDataException or NotSupportedException
            or OperationCanceledException)
        {
            AnsiConsole.MarkupLine(
                $"[red]Playback control failed: {Markup.Escape(GetErrorMessage(ex))}[/]");
        }
    }

    private static void TryTargetAction(Action action)
    {
        try
        {
            action();
        }
        catch (NotSupportedException ex)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Playback unavailable: {Markup.Escape(ex.Message)}[/]");
        }
    }

    private async Task AdjustVolumeAsync(float delta)
    {
        var volume = Math.Clamp(GetTargetVolume() + delta, 0f, 1f);
        if (CurrentTarget is IAsyncPlaybackTargetVolume asyncVolume)
        {
            if (IsTargetMuted())
            {
                await RunAsyncControlAsync(
                    cancellationToken => asyncVolume.SetMutedAsync(false, cancellationToken));
                if (asyncVolume.ReceiverMuted == true)
                    return;
            }

            await RunAsyncControlAsync(
                cancellationToken => asyncVolume.SetVolumeAsync(volume, cancellationToken));
            settings.Muted = asyncVolume.ReceiverMuted ?? false;
            settings.Volume = asyncVolume.ReceiverVolume ?? volume;
        }
        else
        {
            settings.Muted = false;
            settings.Volume = volume;
            ApplyVolume();
        }
        await settingsStore.SaveAsync(settings);
    }

    private void ApplyVolume() =>
        CurrentTarget.Volume = settings.Muted ? 0f : Math.Clamp(settings.Volume, 0f, 1f);

    private float GetTargetVolume() =>
        CurrentTarget is IAsyncPlaybackTargetVolume asyncVolume
            ? asyncVolume.ReceiverVolume ?? settings.Volume
            : settings.Volume;

    private bool IsTargetMuted() =>
        CurrentTarget is IAsyncPlaybackTargetVolume asyncVolume
            ? asyncVolume.ReceiverMuted ?? settings.Muted
            : settings.Muted;

    private async Task ApplyVolumeAsync()
    {
        if (CurrentTarget is not IAsyncPlaybackTargetVolume asyncVolume)
        {
            ApplyVolume();
            return;
        }

        await asyncVolume.SetVolumeAsync(Math.Clamp(settings.Volume, 0f, 1f));
        if (settings.Muted)
            await asyncVolume.SetMutedAsync(true);
    }

    private void SaveLastTrack(AudioTrack track, IPlaybackTarget? target = null)
    {
        settings.LastTrack = new SavedTrack(track.Title, track.ResourceUrl, track.Artist, track.Album);
        settings.LastPositionSeconds = Math.Max(0, (target ?? CurrentTarget).CurrentTime.TotalSeconds);
    }

    private static string FormatTrack(MediaEntry? entry)
    {
        if (entry is not AudioTrack track)
            return entry?.Title ?? string.Empty;

        var metadata = string.Join(" - ", new[] { track.Artist, track.Album }.Where(value => !string.IsNullOrWhiteSpace(value)));
        return string.IsNullOrEmpty(metadata) ? track.Title : $"{track.Title} - {metadata}";
    }

    private static string FormatChoice(Choice choice) =>
        choice.Entry is MediaContainer
            ? $"+ {choice.Label}"
            : choice.Label;

    private static void Shuffle<T>(IList<T> items)
    {
        for (var index = items.Count - 1; index > 0; index--)
        {
            var other = Random.Shared.Next(index + 1);
            (items[index], items[other]) = (items[other], items[index]);
        }
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");

    private enum ChoiceAction
    {
        Entry,
        PlayAll,
        PlayAllShuffled,
        AddAllToQueue,
        Queue,
        PlaybackTarget,
        Search,
        Settings,
        Quit
    }

    private enum TrackAction
    {
        Back,
        Play,
        Add,
        InsertNext,
        Quit
    }

    private enum QueueAction
    {
        Item,
        Next,
        Clear,
        Back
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

    private sealed record QueueChoice(
        string Label,
        int? Index,
        QueueAction Action = QueueAction.Item);

    private enum TargetChoiceAction
    {
        Select,
        TestConnection,
        EnsureSession,
        Back
    }

    private sealed record TargetChoice(
        string Label,
        string? Id,
        TargetChoiceAction Action = TargetChoiceAction.Back);

    private sealed class PlaybackSession(IPlaybackTarget target)
    {
        public IPlaybackTarget Target { get; } = target;
        public PlaybackAction RequestedAction { get; set; } = PlaybackAction.Completed;
        public bool TargetStopRequested { get; set; }
        public bool IsStopping => RequestedAction == PlaybackAction.Stop;
    }
}

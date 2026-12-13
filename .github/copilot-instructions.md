# Copilot instructions for NasAmp

## Project overview

NasAmp is a Windows-only .NET 10 console application that discovers UPnP/DLNA
MediaServers on the local IPv4 network, browses their ContentDirectory, and
plays HTTP audio resources directly through Windows Media Foundation. The
solution contains one executable project at `src/NasAmp/NasAmp.csproj`.

The runtime flow is:

1. `Program.cs` enforces Windows and wires the application services.
2. `Discovery/SsdpMediaServerDiscovery.cs` sends an SSDP `M-SEARCH`, collects
   device-description URLs, and parses them into `MediaServer` records.
3. `Upnp/DeviceDescription.cs` locates the MediaServer ContentDirectory service
   and resolves its control URL.
4. `Upnp/ContentDirectoryClient.cs` sends SOAP `Browse` requests in pages of
   200 entries.
5. `Upnp/DidlLiteParser.cs` converts DIDL-Lite containers and playable audio
   resources into `MediaContainer` and `AudioTrack` records.
6. `UI/MusicBrowser.cs` owns the interactive navigation and delegates playback
   to `Playback/WindowsAudioPlayer.cs`, which uses NAudio and Media Foundation.

The main abstractions (`IMediaServerDiscovery`, `IContentDirectoryClient`, and
`IAudioPlayer`) keep discovery, UPnP browsing, and playback replaceable for
testing or future platform support. `MediaEntry` and its derived records are
the shared boundary between UPnP parsing and the UI.

## Build and run

Run commands from the repository root in PowerShell:

```powershell
dotnet restore NasAmp.sln
dotnet build NasAmp.sln
dotnet run --project src/NasAmp
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r win-x64 --self-contained false -p:EnableSourceLink=false
```

The application requires Windows, an interactive console, an audio output
device, and a UPnP/DLNA MediaServer reachable over IPv4. The queue unit tests are in `tests/NasAmp.Tests`. There is no configured lint
command. Run one test with the standard .NET filter form, for example:

```powershell
dotnet test NasAmp.sln --filter "FullyQualifiedName~Namespace.TypeName.TestName"
```

## Implementation conventions

- Keep the application composition in `Program.cs`; pass dependencies into
  `MusicBrowser` and the protocol clients rather than constructing them in UI
  methods.
- Preserve the protocol boundaries: SSDP discovery produces `MediaServer`,
  device-description parsing resolves the ContentDirectory endpoint, SOAP
  browsing produces XML, and DIDL-Lite parsing produces `MediaEntry` values.
- Resolve relative UPnP URLs against the relevant base URI and accept only
  `http`/`https` resources. Device descriptions may provide `URLBase`; media
  resources are resolved against the device description URL.
- Browse all ContentDirectory pages until `TotalMatches` is reached, or until a
  short page is returned when the total is unavailable. Keep numeric parsing
  culture-invariant and guard index arithmetic with checked operations.
- Treat only `audioItem` DIDL-Lite items with an `http-get` audio resource as
  playable. Prefer the first valid resource and ignore unsupported resources.
- Keep user-visible protocol and playback failures explicit in the console.
  Existing layers catch only expected operational exceptions; do not turn
  malformed XML, failed HTTP requests, cancellation, or playback failures into
  silent success.
- Escape server names, container titles, track titles, and exception messages
  before passing them to Spectre.Console markup.
- `WindowsAudioPlayer` owns the lifetime of `MediaFoundationReader` and
  `WaveOutEvent`. Stop and dispose the current output before replacing it, and
  use `Completion` to distinguish natural playback completion from a user stop.
  Background playback exposes `CurrentTime`, `TotalTime`, `State`, and `Volume`
  through the browser's Now playing controls.
- `MusicBrowser` uses a raw-console vi-style menu rather than
  `SelectionPrompt`: `j`/`k` and arrows navigate, Enter selects, Backspace goes
  back, `h` opens help, and `q`/Esc quits. Playback shortcuts are handled while
  menus are active; Up/Down remain reserved for menu navigation, so volume
  defaults to `-`/`=`.
- Default playback keys are Space pause/resume, Left/Right seek, `-`/`=`
  volume, M mute, N/P next/previous, and X stop. The settings file is
  `%LOCALAPPDATA%\NasAmp\settings.json`; preserve JSON enum names and reserve
  j/k, arrows, Enter, Backspace, h, q, and Esc for menu behavior.
- Menus page their choices according to the terminal height. Keep the playing
  track on the line above the footer and keep time, position, and volume at the
  start of the dynamic footer; update those rows in place rather than clearing
  and redrawing the whole menu for playback-only changes.
- `MusicBrowser` builds a queue from sibling audio tracks, searches recursively
  from the server root when server-side UPnP Search is unavailable, supports
  ordered and shuffled queues, retries interrupted playback up to three times, and
  stores volume, mute, optional auto-resume state, and configurable keyboard
  shortcuts in `AppSettingsStore`. Auto-resume must use the persisted
  `SelectedServerStore` server rather than a newly selected server, and playback
  state is saved before stopping so the next run can resume the same stream.
- `PlaybackQueue` is application-level and target-agnostic. It owns the current
  track, upcoming tracks, queue ordering, removal, clearing, and previous/next
  advancement; do not couple it to `IAudioPlayer`, VLC, UPnP renderers, or
  persistence. The UI translates browse selections into queue operations and
  the playback layer consumes the current `AudioTrack`.
- Use nullable reference types and implicit usings as enabled by the project.
  Follow the existing file-scoped namespaces, primary constructors, records for
  transport/domain values, and async APIs with optional cancellation tokens.
- Network discovery is intentionally IPv4-only and uses SSDP multicast
  `239.255.255.250:1900`; changes to discovery must account for firewall,
  timeout, cancellation, and duplicate-location behavior.
- `SelectedServerStore` persists the selected server under the user's local
  application data. On startup, match the saved server by description URL,
  control URL, or a unique server name, and refresh the saved endpoint after
  confirming the current server.

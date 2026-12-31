# Copilot instructions for NasAmp

## Project overview

NasAmp is a cross-platform .NET 10 console application that discovers
UPnP/DLNA MediaServers on the local IPv4 network, browses their
ContentDirectory, and plays HTTP audio resources locally or through
Chromecast. The solution contains one executable project at
`src/NasAmp/NasAmp.csproj`.

The runtime flow is:

1. `Program.cs` selects the platform-local playback target and wires the
   application services.
2. `Discovery/SsdpMediaServerDiscovery.cs` sends an SSDP `M-SEARCH`, collects
   device-description URLs, and parses them into `MediaServer` records.
3. `Discovery/SsdpMediaRendererDiscovery.cs` performs a best-effort SSDP scan
    for MediaRenderers and registers discovered identities in the playback
    target catalog. It never performs remote playback control.
4. `Upnp/DeviceDescription.cs` locates the MediaServer ContentDirectory service
   and resolves its control URL.
5. `Upnp/ContentDirectoryClient.cs` sends SOAP `Browse` requests in pages of
   200 entries.
6. `Upnp/DidlLiteParser.cs` converts DIDL-Lite containers and playable audio
   resources into `MediaContainer` and `AudioTrack` records.
7. `Playback/PlaybackTargetCatalog.cs` owns the available playback
    destinations and the current selection. `UI/MusicBrowser.cs` owns the
    interactive navigation and delegates playback through the selected target;
    `Playback/WindowsAudioPlayer.cs` is the local NAudio/Media Foundation
    implementation, while `Playback/FfplayAudioPlayer.cs` is the Linux/macOS
    external-process implementation.

The main abstractions (`IMediaServerDiscovery`, `IContentDirectoryClient`, and
`IPlaybackTarget`) keep discovery, UPnP browsing, and playback replaceable for
testing or future platform support. `MediaEntry` and its derived records are
the shared boundary between UPnP parsing and the UI.

## Build and run

Run commands from the repository root in PowerShell:

```powershell
dotnet restore NasAmp.sln
dotnet build NasAmp.sln
dotnet run --project src/NasAmp
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r win-x64 --self-contained true
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r linux-x64 --self-contained true
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r osx-arm64 --self-contained true
```

The application requires Windows, Linux, or macOS, an interactive console, an
audio output device, and a UPnP/DLNA MediaServer reachable over IPv4. Linux
and macOS local playback also require `ffplay` from FFmpeg on `PATH`.
`Directory.Build.props` is the single version source. Update `CHANGELOG.md` for
user-visible changes and follow `RELEASING.md` for tagged releases. The queue
unit tests are in `tests/NasAmp.Tests`; release-note extractor tests are in
`tests/release_notes`. There is no configured lint command. Run one test with the
standard .NET filter form, for example:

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
- `IPlaybackTarget` is the application playback-destination boundary. It
  accepts `AudioTrack` values and exposes only the controls currently required
  by the UI; `WindowsAudioPlayer` is the local implementation. Keep
  `PlaybackQueue` independent of this interface so future UPnP/DLNA or Cast
  targets can consume the same queued tracks.
- `PlaybackTargetCatalog` requires at least one target, selects the target
  with ID `local` by default when present, and exposes the selected target for
  playback commands. Target selection belongs in composition/UI state, not in
  `PlaybackQueue`; future renderer discovery should create
  `PlaybackTargetInfo` values and add them to the catalog.
- `ISsdpDiscoveryTransport` keeps multicast SSDP and HTTP device-description
  access injectable. `SsdpMediaRendererDiscovery` only registers valid
  MediaRenderer descriptions, deduplicates by UDN, and removes renderer IDs
  that are absent on a successful refresh. The composition root performs an
  initial refresh and continues refreshing periodically. Discovery failures
  are ignored so local playback remains available; removing a selected
  renderer falls back to the catalog's local target without changing
  `PlaybackQueue`.
- `UnavailablePlaybackTarget` is a generic placeholder for discovered
  renderers until remote control is implemented. Do not add AVTransport,
  RenderingControl, Chromecast, or vendor-specific behavior to it.
- Discovery diagnostics are written at runtime to `discovery.log` in the
  application's current working directory; preserve stage-specific logging when
  changing the SSDP or MediaRenderer discovery path.
- Chromecast discovery is separate from SSDP/UPnP discovery and uses
  `IChromecastDiscoveryTransport` over `_googlecast._tcp.local`. Keep DIAL,
  Sony ScalarWebAPI, and IRCC endpoints out of Cast registration. The current
  Cast target is discovery-only; do not add Cast V2 control or vendor-specific
  Sony playback behavior without an explicit scope change.
- Cast V2 connection/session code belongs under `Cast/` and must remain behind
  injectable transport boundaries. MusicBrowser may invoke the generic target
  diagnostics interface, but must not know Cast namespaces, protobuf framing,
  request IDs, receiver IDs, session IDs, transport IDs, or Cast JSON.
- Cast framing rejects zero-length and frames larger than 4 MiB. Cast TLS
  certificate exceptions are isolated to private or `.local` mDNS-discovered
  endpoints; never change global certificate validation.
- `MusicBrowser` uses a raw-console vi-style menu rather than
  `SelectionPrompt`: `j`/`k` and arrows navigate, Enter selects, Backspace goes
  back, `h` opens help, and `q`/Esc quits. Playback shortcuts are handled while
  menus are active; Up/Down remain reserved for menu navigation, so volume
  defaults to `-`/`=`.
- Default playback keys are Space pause/resume, Left/Right seek, `-`/`=`
  volume, M mute, N/P next/previous, and X stop. Settings are stored under
  .NET's per-user local application-data location on each supported platform;
  preserve JSON enum names and reserve j/k, arrows, Enter, Backspace, h, q,
  and Esc for menu behavior.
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

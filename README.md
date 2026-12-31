# NasAmp

[![CI](https://github.com/goodtimetribe/nas-amp/actions/workflows/ci.yml/badge.svg)](https://github.com/goodtimetribe/nas-amp/actions/workflows/ci.yml)
[![Release](https://github.com/goodtimetribe/nas-amp/actions/workflows/release.yml/badge.svg)](https://github.com/goodtimetribe/nas-amp/actions/workflows/release.yml)

NasAmp is an open-source, cross-platform console music browser and player for
standard UPnP/DLNA MediaServers. It discovers compatible servers on the local
network, browses their ContentDirectory, and plays selected audio locally or
on a discovered Chromecast target. The console UI remains the application's
primary interface; no desktop GUI or web service is required.

Windows local playback uses Windows Media Foundation through NAudio. Linux and
macOS local playback uses `ffplay` (from FFmpeg) as the audio process, while
discovery, browsing, queue management, settings, and Chromecast support remain
implemented in NasAmp. For Chromecast playback, NasAmp serves the selected
resource through a temporary LAN-local HTTP endpoint and loads it into the
receiver's Default Media Receiver. The application queue remains authoritative
for all destinations.

## Requirements

- Windows 10/11, Linux, or macOS
- [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0), or the
  .NET 10 SDK to build from source
- An interactive terminal and an available audio output device
- On Linux or macOS, `ffplay` from FFmpeg available on `PATH`
- A UPnP MediaServer on the same IPv4 network, with SSDP multicast and HTTP
  traffic allowed by the firewall
- Optional: a Chromecast-compatible receiver on the same LAN, with Cast
  discovery and receiver TCP/TLS traffic allowed

Install FFmpeg with the package manager appropriate for the Unix platform (for
example `apt install ffmpeg`, `dnf install ffmpeg`, `pacman -S ffmpeg`, or
`brew install ffmpeg`). NasAmp reports a concise error when `ffplay` is
missing instead of silently disabling local playback.

## Download a release

When a release is available, download a prebuilt archive from the
[latest GitHub Release](https://github.com/goodtimetribe/nas-amp/releases/latest).
Releases provide self-contained Windows, Linux, and macOS archives for x64 and
ARM64, plus a `SHA256SUMS.txt` file. On Windows, extract the archive and run
`NasAmp.exe`. On Linux or macOS, extract the archive and run `./NasAmp`; install
`ffplay` from FFmpeg before using local playback.

The first tagged release will publish these assets automatically. Current
workflow readiness is visible in the
[Release Actions](https://github.com/goodtimetribe/nas-amp/actions/workflows/release.yml);
no release is created from an ordinary branch or pull request.

## Build and run

From the repository root:

```text
dotnet restore NasAmp.sln
dotnet build NasAmp.sln
dotnet run --project src/NasAmp
dotnet test NasAmp.sln
```

Framework-dependent archives can be published for the declared targets:

```text
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r win-x64 --self-contained false
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r linux-x64 --self-contained false
dotnet publish src/NasAmp/NasAmp.csproj -c Release -r osx-arm64 --self-contained false
```

`win-arm64`, `linux-arm64`, and `osx-x64` are also declared runtime targets.

## Console workflow

Use j/k or the arrow keys and Enter to select a server and navigate its
containers. Select an audio track to start background playback; you can
continue browsing while it plays. Backspace goes back, h shows help, and q or
Esc quits. Playback defaults are Space to pause/resume, Left/Right to seek,
-/= to adjust volume, M to mute, N/P for next/previous, and X to stop.
Shortcuts are configurable from Settings or by editing the platform-specific
settings file.

The refreshed console layout has a persistent header, item and target context,
an inline queue/duration footer, a dedicated now-playing line, and transient
action feedback. Long folders are paged to fit the terminal; j/k and the arrow
keys continue across page boundaries. Press h for a compact key table.

Folders containing tracks offer both ordered and shuffled playback.
Selecting a track offers "Play now", "Add to queue", or "Insert next".
Folders also offer "Add all tracks to queue". The Queue screen displays the
current item and upcoming playback order, and supports removing an item,
moving it up or down, clearing upcoming items, and starting the next queued
item. Queue edits apply immediately to both local and Chromecast playback
without restarting the current track. The `N`/Next shortcut advances the
application queue; queue contents are not persisted.
The root menu's playback-destination entry lists available targets and lets
you select the active one. The platform-local playback target is selected by
default.
Chromecast targets are discovered automatically and can be selected before
starting playback. Changing targets stops active playback but leaves the
application queue unchanged.
NasAmp also performs a best-effort SSDP scan for UPnP/DLNA MediaRenderers at
startup and refreshes the renderer list periodically. Discovered renderer
names appear as destinations, but remote playback control is not implemented
yet; selecting one is only preparation for a future renderer target. Discovery
diagnostics are written to `discovery.log` in the application's current
working directory.
Chromecast-capable devices are discovered separately through mDNS/DNS-SD using
`_googlecast._tcp.local`. Only standard Cast advertisements create Cast
targets; other discovery service types do not.
Cast targets are registered with stable metadata. Cast V2 TLS framing, protobuf
messages, receiver status, heartbeat, and Default Media Receiver session setup
are implemented behind injectable transport boundaries.
When a Cast target is selected, NasAmp registers an opaque HTTP media resource
on a LAN-local listener and sends a single-track media `LOAD` to the receiver.
The receiver must be able to reach the advertised LAN address; firewall or
network-isolation rules that block that HTTP connection prevent playback.

Cast playback supports common MP3, M4A/MP4, AAC, WAV, and FLAC extensions
without transcoding. Pause, resume, stop, seek, receiver volume, and mute are
available through the active Cast session. Natural completion automatically
loads the next item from the same NasAmp application queue while reusing the
healthy Cast connection, receiver session, and application transport. Duplicate
or stale receiver status messages do not advance the queue twice. The final
track leaves the Cast target selected and reports queue completion.
Receiver-side queueing, repeat, shuffle, crossfade, preloading, and album-art
serving remain out of scope.
Cast frames are length-prefixed with a four-byte big-endian size and are
limited to 4 MiB to prevent unbounded allocations from malformed input.
Cast TLS validation is isolated to the Cast transport: trusted certificates
are accepted normally, while valid self-signed/name-mismatched certificates
are accepted only for mDNS-discovered private or `.local` endpoints. Global
certificate validation is not changed.
From the Playback destinations menu, use `Test connection/status` to exercise
the selected Cast endpoint without launching an application or changing the
queue. `Ensure Default Media Receiver session` is a separate explicit
operation that reuses or launches `CC1AD845`; it does not send media LOAD.
Detailed Cast and media-server diagnostics remain in `discovery.log`; the
interactive console shows only concise playback status.

## Settings and persistence

Settings use .NET's per-user local application-data location:

| Platform | Default directory |
|---|---|
| Windows | `%LOCALAPPDATA%\NasAmp` |
| Linux | `$XDG_DATA_HOME/NasAmp` or `~/.local/share/NasAmp` |
| macOS | `~/Library/Application Support/NasAmp` |

`settings.json` stores volume, mute, auto-resume, playback shortcuts, and the
last playable track/position. `selected-server.json` stores the selected
MediaServer identity and endpoints. Queue contents are intentionally
session-only.

The available folders depend on the server. The root menu also supports
library search and settings; auto-resume and keyboard shortcuts can be
configured there.
The server picker shows the number of root items discovered for each server.
When auto-resume is enabled, NasAmp uses the last selected server and resumes
the last saved track position before opening the browser.

## Platform and capability notes

The application uses SSDP discovery, UPnP ContentDirectory Browse, DIDL-Lite,
and HTTP audio resources. Browsing is paged. Search uses the server's UPnP
Search action when available and falls back to recursive browsing. Discovery
is IPv4 only; servers on other subnets may not be found.

On Windows, Media Foundation determines which streamed formats are playable.
On Linux/macOS, ffplay determines codec support; the executable is installed
and managed by the user rather than bundled with NasAmp. The Unix player
provides pause/resume through POSIX process signals. Seeking or changing
volume restarts ffplay at the current timestamp, which can cause a brief
interruption and re-open the HTTP stream. Stream duration is currently shown as
`live` on Linux/macOS because the player does not probe metadata with
`ffprobe`; position tracking is maintained from process runtime.

If `ffplay` is unavailable, local playback fails explicitly. Chromecast
targets and the rest of the browser remain available, so a remote-only
Chromecast workflow is still possible. UPnP/DLNA renderer destinations are
discovery-only and do not implement remote AVTransport control yet.

## Architecture

The solution contains one console project with `Discovery`, `Upnp`, `Media`,
`Cast`, `Playback`, `Settings`, and `UI` boundaries. `IPlaybackTarget` keeps
the queue independent from local and Chromecast implementations;
`IAsyncPlaybackTargetControls` and `IAsyncPlaybackTargetVolume` opt into
remote or external-process control capabilities. `LocalPlaybackTargetFactory`
is the platform composition seam: it selects Media Foundation on Windows and
ffplay on Linux/macOS.

Spectre.Console handles terminal rendering, while `MusicBrowser` owns raw
vi-style input and playback navigation. NAudio implements Windows audio.
`HttpClient` handles HTTP/SOAP, BCL networking handles SSDP, and the
MIT-licensed Haukcode.Mdns package handles Cast discovery. UPnP rendering,
Cast transport/session logic, queue state, settings, and the console UI are
isolated so platform or transport additions do not require rewriting the
browser.

## Project resources

- [What's New / Changelog](CHANGELOG.md)
- [Contributing](CONTRIBUTING.md)
- [Release process](RELEASING.md)
- [Security policy](SECURITY.md)
- [Support](SUPPORT.md)
- [Code of Conduct](CODE_OF_CONDUCT.md)
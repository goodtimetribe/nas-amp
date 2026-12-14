# NasAmp

NasAmp is an open-source Windows console music browser and player for
UPnP/DLNA MediaServers, including Synology MediaServer. It discovers servers
on the local network, browses their ContentDirectory, and streams audio directly
to the Windows audio system. It does not launch an external player.

## Requirements

- Windows with Media Foundation and an audio output device
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build and run
- A UPnP MediaServer on the same IPv4 network, with SSDP multicast and HTTP
  traffic allowed by the firewall

```powershell
dotnet restore NasAmp.sln
dotnet build NasAmp.sln
dotnet run --project src/NasAmp
```

Use j/k or the arrow keys and Enter to select a server and navigate its
containers. Select an audio track to start background playback; you can
continue browsing while it plays. Backspace goes back, h shows help, and q or
Esc quits. Playback defaults are Space to pause/resume, Left/Right to seek,
-/= to adjust volume, M to mute, N/P for next/previous, and X to stop.
Shortcuts are configurable in `%LOCALAPPDATA%\NasAmp\settings.json`.

The footer shows the active controls and playback position. Long folders are
paged to fit the terminal; j/k and the arrow keys continue across page
boundaries.
Folders containing tracks offer both ordered and shuffled playback.
Selecting a track offers "Play now" or "Add to queue". Folders also offer
"Add all tracks to queue". The Queue screen displays the current item and
upcoming playback order, and supports removing an item, moving it up or down,
clearing upcoming items, and starting the next queued item. The `N`/Next
shortcut advances the application queue; queue contents are not persisted.
The root menu's playback-destination entry lists available targets and lets
you select the active one. Local Windows playback is selected by default;
changing targets stops active local playback but leaves the application queue
unchanged.
NasAmp also performs a best-effort SSDP scan for UPnP/DLNA MediaRenderers at
startup and refreshes the renderer list periodically. Discovered renderer
names appear as destinations, but remote playback control is not implemented
yet; selecting one is only preparation for a future renderer target. Discovery
diagnostics are written to `discovery.log` in the application's current
working directory.
Chromecast-capable devices are discovered separately through mDNS/DNS-SD using
`_googlecast._tcp.local`; DIAL and Sony-specific SSDP endpoints do not create
Cast targets. Cast targets are registered with stable metadata. Cast V2 TLS framing,
protobuf messages, receiver status, heartbeat, and default media receiver
session setup are implemented behind injectable transport boundaries. Selecting
a Cast target and playing a supported local track registers an opaque HTTP media
resource on a LAN-local listener and sends a single-track media `LOAD` to the
Default Media Receiver. The current playback slice supports common MP3, M4A/MP4,
AAC, WAV, and FLAC extensions without transcoding, plus remote pause, resume,
stop, seek, volume, and mute using the active Cast session. Chromecast playback
advances through NasAmp's application queue after natural `FINISHED` status;
receiver-side queueing, repeat, shuffle, and album-art serving remain out of scope.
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
The available folders depend on the server. The root menu also supports
library search and settings; auto-resume and keyboard shortcuts can be
configured there.
The server picker shows the number of root items discovered for each server.
When auto-resume is enabled, NasAmp uses the last selected server and resumes
the last saved track position before opening the browser.

## Current scope

Version 0.1 uses SSDP discovery, UPnP ContentDirectory Browse, DIDL-Lite, and
HTTP audio resources. Browsing is paged. Windows Media Foundation determines
which streamed formats are playable, so not every server resource or codec
will work. Search uses the server's UPnP Search action when available and
falls back to recursive browsing. The application queue is separate from
media discovery and the local playback target; persistent playlists are not
supported.
Discovery is IPv4 only; servers on other subnets may not be found.

The solution contains one console project, with separate `Discovery`, `Upnp`,
`Media`, `Playback`, and `UI` folders. It uses Spectre.Console for the UI,
NAudio for local playback, `HttpClient` for HTTP/SOAP, and .NET sockets for
SSDP. Chromecast discovery uses the MIT-licensed Haukcode.Mdns package for
mDNS/DNS-SD browsing. Playback destinations are represented by `IPlaybackTarget`; implementations include local Windows playback and the
single-track Chromecast target. Renderer discovery uses the well-known
SSDP/UPnP protocols through BCL networking and is isolated from playback
control. The application queue remains independent of the destination.

## Synology reference

The generic UPnP implementation has not yet been adjusted against the
existing PowerShell script or a particular NAS. When sharing that script,
include its discovery, device-description, Browse/SOAP, DIDL-Lite, and resource
URL handling, plus any relevant sample responses or errors. Remove credentials,
tokens, public addresses, and other private information first.
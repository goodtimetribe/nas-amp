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
NAudio for playback, `HttpClient` for HTTP/SOAP, and .NET sockets for SSDP.

## Synology reference

The generic UPnP implementation has not yet been adjusted against the
existing PowerShell script or a particular NAS. When sharing that script,
include its discovery, device-description, Browse/SOAP, DIDL-Lite, and resource
URL handling, plus any relevant sample responses or errors. Remove credentials,
tokens, public addresses, and other private information first.
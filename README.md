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
dotnet run --project src/NasAmp
```

Use the arrow keys and Enter to select a server and navigate its containers.
Select an audio track to play it; press any key to stop and return to browsing.
The available folders depend on the server. Select Back to go up, or Exit at
the root to quit.

## Current scope

Version 0.1 uses SSDP discovery, UPnP ContentDirectory Browse, DIDL-Lite, and
HTTP audio resources. Browsing is paged. Windows Media Foundation determines
which streamed formats are playable, so not every server resource or codec
will work. The app does not yet support search, pause, seeking, playlists,
volume controls, or automatic next/previous tracks. Discovery is IPv4 only;
servers on other subnets may not be found.

The solution contains one console project, with separate `Discovery`, `Upnp`,
`Media`, `Playback`, and `UI` folders. It uses Spectre.Console for the UI,
NAudio for playback, `HttpClient` for HTTP/SOAP, and .NET sockets for SSDP.

## Synology reference

The generic UPnP implementation has not yet been adjusted against the
existing PowerShell script or a particular NAS. When sharing that script,
include its discovery, device-description, Browse/SOAP, DIDL-Lite, and resource
URL handling, plus any relevant sample responses or errors. Remove credentials,
tokens, public addresses, and other private information first.
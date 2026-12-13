using System.Xml.Linq;
using NasAmp.Media;

namespace NasAmp.Upnp;

public static class DidlLiteParser
{
    public static IReadOnlyList<MediaEntry> Parse(string xml, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        var document = XDocument.Parse(xml);
        XNamespace didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
        var entries = new List<MediaEntry>();

        foreach (var element in document.Root?.Elements() ?? [])
        {
            var id = (string?)element.Attribute("id");
            if (string.IsNullOrEmpty(id)) continue;
            var title = (string?)element.Element(dc + "title") ?? "(untitled)";
            if (element.Name == didl + "container")
            {
                entries.Add(new MediaContainer(id, title));
            }
            else if (element.Name == didl + "item"
                && ((string?)element.Element(upnp + "class"))?.StartsWith("object.item.audioItem", StringComparison.OrdinalIgnoreCase) == true)
            {
                var artist = (string?)element.Element(dc + "creator");
                var album = (string?)element.Element(upnp + "album");
                var albumArtText = (string?)element.Element(upnp + "albumArtURI");
                var albumArtUrl = Uri.TryCreate(baseUri, albumArtText?.Trim(), out var parsedAlbumArt)
                    && (parsedAlbumArt.Scheme == Uri.UriSchemeHttp || parsedAlbumArt.Scheme == Uri.UriSchemeHttps)
                    ? parsedAlbumArt
                    : null;
                foreach (var resource in element.Elements(didl + "res"))
                {
                    var protocol = ((string?)resource.Attribute("protocolInfo"))?.Split(':');
                    if (protocol is not { Length: >= 3 } || !protocol[0].Equals("http-get", StringComparison.OrdinalIgnoreCase)
                        || (!protocol[2].StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && protocol[2] != "*"))
                        continue;
                    if (Uri.TryCreate(baseUri, resource.Value.Trim(), out var url)
                        && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps))
                    {
                        entries.Add(new AudioTrack(id, title, url, artist, album, albumArtUrl));
                        break;
                    }
                }
            }
        }
        return entries;
    }
}

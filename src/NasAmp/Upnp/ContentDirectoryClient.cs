using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using NasAmp.Discovery;
using NasAmp.Media;

namespace NasAmp.Upnp;

public sealed class ContentDirectoryClient(HttpClient httpClient) : IContentDirectoryClient
{
    private const int PageSize = 200;

    public async Task<IReadOnlyList<MediaEntry>> BrowseAsync(MediaServer server, string containerId, CancellationToken cancellationToken = default)
    {
        var entries = new List<MediaEntry>();
        uint index = 0;
        while (true)
        {
            XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
            XNamespace service = server.ServiceType;
            var envelope = new XDocument(new XElement(soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", soap),
                new XAttribute(soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
                new XElement(soap + "Body",
                    new XElement(service + "Browse",
                        new XElement("ObjectID", containerId),
                        new XElement("BrowseFlag", "BrowseDirectChildren"),
                        new XElement("Filter", "*"),
                        new XElement("StartingIndex", index),
                        new XElement("RequestedCount", PageSize),
                        new XElement("SortCriteria", "")))));

            using var request = new HttpRequestMessage(HttpMethod.Post, server.ControlUrl);
            request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{server.ServiceType}#Browse\"");
            request.Content = new StringContent(envelope.ToString(), Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/xml; charset=\"utf-8\"");
            using var response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = XDocument.Parse(xml);
            var result = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Result")?.Value
                ?? throw new InvalidDataException("Browse response did not contain a Result.");
            entries.AddRange(DidlLiteParser.Parse(result, server.DescriptionUrl));

            var returnedText = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "NumberReturned")?.Value;
            if (!uint.TryParse(returnedText, NumberStyles.None, CultureInfo.InvariantCulture, out var returned))
                throw new InvalidDataException("Browse response did not contain a valid NumberReturned.");
            if (returned == 0)
                break;
            index = checked(index + returned);
            var totalText = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "TotalMatches")?.Value;
            if (uint.TryParse(totalText, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
            {
                if (index >= total) break;
            }
            else if (returned < PageSize) break;
        }
        return entries;
    }

    public async Task<IReadOnlyList<MediaEntry>> SearchAsync(
        MediaServer server,
        string searchTerm,
        CancellationToken cancellationToken = default)
    {
        var entries = new List<MediaEntry>();
        uint index = 0;
        var escapedTerm = searchTerm.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        var criteria = $"dc:title contains \"{escapedTerm}\" or dc:creator contains \"{escapedTerm}\" " +
            $"or upnp:album contains \"{escapedTerm}\"";

        while (true)
        {
            XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
            XNamespace service = server.ServiceType;
            var envelope = new XDocument(new XElement(soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", soap),
                new XAttribute(soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
                new XElement(soap + "Body",
                    new XElement(service + "Search",
                        new XElement("ContainerID", "0"),
                        new XElement("SearchCriteria", criteria),
                        new XElement("Filter", "*"),
                        new XElement("StartingIndex", index),
                        new XElement("RequestedCount", 0),
                        new XElement("SortCriteria", "")))));

            using var request = new HttpRequestMessage(HttpMethod.Post, server.ControlUrl);
            request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{server.ServiceType}#Search\"");
            request.Content = new StringContent(envelope.ToString(), Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/xml; charset=\"utf-8\"");
            using var response = await httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = XDocument.Parse(xml);
            var result = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Result")?.Value
                ?? throw new InvalidDataException("Search response did not contain a Result.");
            entries.AddRange(DidlLiteParser.Parse(result, server.DescriptionUrl));

            var returnedText = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "NumberReturned")?.Value;
            if (!uint.TryParse(returnedText, NumberStyles.None, CultureInfo.InvariantCulture, out var returned)
                || returned == 0)
                break;

            index = checked(index + returned);
            var totalText = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "TotalMatches")?.Value;
            if (uint.TryParse(totalText, NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                && index >= total)
                break;
        }

        return entries;
    }
}

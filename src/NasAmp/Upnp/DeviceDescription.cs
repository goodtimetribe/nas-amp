using System.Xml.Linq;
using NasAmp.Discovery;

namespace NasAmp.Upnp;

public static class DeviceDescription
{
    public static MediaServer? Parse(string xml, Uri location)
    {
        var document = XDocument.Parse(xml);
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        var baseText = (string?)document.Root?.Element(ns + "URLBase");
        var baseUri = Uri.TryCreate(baseText, UriKind.Absolute, out var specifiedBase) ? specifiedBase : location;

        foreach (var device in document.Descendants(ns + "device"))
        {
            var deviceType = (string?)device.Element(ns + "deviceType");
            if (deviceType?.StartsWith("urn:schemas-upnp-org:device:MediaServer:", StringComparison.OrdinalIgnoreCase) != true)
                continue;

            var service = device.Element(ns + "serviceList")?.Elements(ns + "service")
                .FirstOrDefault(element => ((string?)element.Element(ns + "serviceType"))?
                    .StartsWith("urn:schemas-upnp-org:service:ContentDirectory:", StringComparison.OrdinalIgnoreCase) == true);
            var serviceType = (string?)service?.Element(ns + "serviceType");
            var control = (string?)service?.Element(ns + "controlURL");
            if (string.IsNullOrWhiteSpace(serviceType) || string.IsNullOrWhiteSpace(control)
                || !Uri.TryCreate(baseUri, control, out var controlUri)
                || (controlUri.Scheme != Uri.UriSchemeHttp && controlUri.Scheme != Uri.UriSchemeHttps))
                continue;

            var name = (string?)device.Element(ns + "friendlyName");
            return new MediaServer(string.IsNullOrWhiteSpace(name) ? location.Host : name, location, controlUri, serviceType);
        }

        return null;
    }
}

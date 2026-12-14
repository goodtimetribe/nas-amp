using System.Xml.Linq;
using NasAmp.Discovery;

namespace NasAmp.Upnp;

public sealed record MediaRendererDescription(
    string Id,
    string FriendlyName,
    Uri DescriptionUrl);

public sealed record DeviceDescriptionInspection(
    string? RootFriendlyName,
    string? Manufacturer,
    string? ModelName,
    IReadOnlyList<string> DeviceTypes,
    IReadOnlyList<string> ServiceTypes);

public static class DeviceDescription
{
    public static bool TryParseMediaRenderer(
        string xml,
        Uri location,
        out MediaRendererDescription renderer,
        out string rejectionReason)
    {
        renderer = null!;
        rejectionReason = string.Empty;
        var document = XDocument.Parse(xml);
        var inspection = Inspect(document);
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        var device = document.Descendants(ns + "device")
            .FirstOrDefault(element => IsMediaRendererDeviceType(
                (string?)element.Element(ns + "deviceType")));
        if (device is null)
        {
            rejectionReason = "no MediaRenderer deviceType found";
            return false;
        }

        var id = (string?)device.Element(ns + "UDN");
        if (string.IsNullOrWhiteSpace(id))
        {
            rejectionReason = "MediaRenderer UDN is missing";
            return false;
        }

        var name = (string?)device.Element(ns + "friendlyName");
        renderer = new MediaRendererDescription(
            id,
            string.IsNullOrWhiteSpace(name) ? location.Host : name,
            location);
        return true;
    }

    public static DeviceDescriptionInspection Inspect(string xml)
    {
        var document = XDocument.Parse(xml);
        return Inspect(document);
    }

    public static MediaRendererDescription? ParseMediaRenderer(string xml, Uri location)
    {
        return TryParseMediaRenderer(xml, location, out var renderer, out _)
            ? renderer
            : null;
    }

    public static MediaServer? Parse(string xml, Uri location)
    {
        var document = XDocument.Parse(xml);
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        var baseText = (string?)document.Root?.Element(ns + "URLBase");
        var baseUri = Uri.TryCreate(baseText, UriKind.Absolute, out var specifiedBase) ? specifiedBase : location;

        foreach (var device in document.Descendants(ns + "device"))
        {
            var deviceType = (string?)device.Element(ns + "deviceType");
            if (!IsDeviceType(deviceType, "MediaServer"))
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

    private static DeviceDescriptionInspection Inspect(XDocument document)
    {
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        var rootDevice = document.Root?.Element(ns + "device");
        var devices = document.Descendants(ns + "device").ToList();
        var deviceTypes = devices
            .Select(device => ((string?)device.Element(ns + "deviceType"))?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var serviceTypes = devices
            .SelectMany(device => device.Element(ns + "serviceList")?.Elements(ns + "service")
                .Select(service => ((string?)service.Element(ns + "serviceType"))?.Trim())
                ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DeviceDescriptionInspection(
            ((string?)rootDevice?.Element(ns + "friendlyName"))?.Trim(),
            ((string?)rootDevice?.Element(ns + "manufacturer"))?.Trim(),
            ((string?)rootDevice?.Element(ns + "modelName"))?.Trim(),
            deviceTypes,
            serviceTypes);
    }

    private static bool IsMediaRendererDeviceType(string? deviceType) =>
        IsDeviceType(deviceType, "MediaRenderer");

    private static bool IsDeviceType(string? deviceType, string expectedType)
    {
        if (string.IsNullOrWhiteSpace(deviceType))
            return false;

        var parts = deviceType.Trim().Split(':');
        return parts.Length >= 5
            && parts[0].Equals("urn", StringComparison.OrdinalIgnoreCase)
            && parts[1].Equals("schemas-upnp-org", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("device", StringComparison.OrdinalIgnoreCase)
            && parts[3].Equals(expectedType, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(parts[4], out var version)
            && version > 0;
    }
}

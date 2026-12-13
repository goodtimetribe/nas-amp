namespace NasAmp.Discovery;

public sealed record MediaServer(string Name, Uri DescriptionUrl, Uri ControlUrl, string ServiceType);

public interface IMediaServerDiscovery
{
    Task<IReadOnlyList<MediaServer>> DiscoverAsync(CancellationToken cancellationToken = default);
}

using NasAmp.Discovery;
using NasAmp.Media;

namespace NasAmp.Upnp;

public interface IContentDirectoryClient
{
    Task<IReadOnlyList<MediaEntry>> BrowseAsync(MediaServer server, string containerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaEntry>> SearchAsync(MediaServer server, string searchTerm, CancellationToken cancellationToken = default);
}

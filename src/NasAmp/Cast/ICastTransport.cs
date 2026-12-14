using NasAmp.Cast.Protocol;

namespace NasAmp.Cast;

public interface ICastTransport : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task SendAsync(CastMessage message, CancellationToken cancellationToken = default);
    Task<CastMessage> ReceiveAsync(CancellationToken cancellationToken = default);
}

public interface ICastTransportFactory
{
    // The returned transport is already connected and ready for Cast frames.
    Task<ICastTransport> ConnectAsync(
        CastEndpoint endpoint,
        CancellationToken cancellationToken = default);
}

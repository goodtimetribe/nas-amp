namespace NasAmp.Playback;

public interface IAsyncPlaybackTargetVolume
{
    float? ReceiverVolume { get; }
    bool? ReceiverMuted { get; }
    Task SetVolumeAsync(float level, CancellationToken cancellationToken = default);
    Task SetMutedAsync(bool muted, CancellationToken cancellationToken = default);
}

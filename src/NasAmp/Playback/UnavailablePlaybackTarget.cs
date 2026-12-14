using NasAmp.Media;

namespace NasAmp.Playback;

public sealed class UnavailablePlaybackTarget : IPlaybackTarget
{
    public Task Completion => Task.CompletedTask;
    public AudioPlaybackState State => AudioPlaybackState.Stopped;
    public TimeSpan CurrentTime => TimeSpan.Zero;
    public TimeSpan? TotalTime => null;
    public float Volume { get; set; } = 1f;

    public Task PlayAsync(AudioTrack track) =>
        Task.FromException(new NotSupportedException(
            "Remote playback is not implemented for this target."));

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    public void Seek(TimeSpan position)
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

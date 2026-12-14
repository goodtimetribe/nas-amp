using NasAmp.Media;

namespace NasAmp.Playback;

public enum AudioPlaybackState
{
    Stopped,
    Playing,
    Paused
}

public interface IPlaybackTarget : IDisposable
{
    Task Completion { get; }
    AudioPlaybackState State { get; }
    TimeSpan CurrentTime { get; }
    TimeSpan? TotalTime { get; }
    float Volume { get; set; }
    Task PlayAsync(AudioTrack track);
    void Pause();
    void Resume();
    void Seek(TimeSpan position);
    void Stop();
}

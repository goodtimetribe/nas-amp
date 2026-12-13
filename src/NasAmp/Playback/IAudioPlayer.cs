namespace NasAmp.Playback;

public enum AudioPlaybackState
{
    Stopped,
    Playing,
    Paused
}

public interface IAudioPlayer : IDisposable
{
    Task Completion { get; }
    AudioPlaybackState State { get; }
    TimeSpan CurrentTime { get; }
    TimeSpan? TotalTime { get; }
    float Volume { get; set; }
    Task PlayAsync(Uri resourceUrl);
    void Pause();
    void Resume();
    void Seek(TimeSpan position);
    void Stop();
}

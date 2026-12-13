namespace NasAmp.Playback;

public interface IAudioPlayer : IDisposable
{
    Task Completion { get; }
    Task PlayAsync(Uri resourceUrl);
    void Stop();
}

using System.Runtime.Versioning;
using NAudio.Wave;

namespace NasAmp.Playback;

[SupportedOSPlatform("windows")]
public sealed class WindowsAudioPlayer : IAudioPlayer
{
    private MediaFoundationReader? reader;
    private WaveOutEvent? output;

    public Task Completion { get; private set; } = Task.CompletedTask;

    public async Task PlayAsync(Uri resourceUrl)
    {
        Stop();
        await Task.Run(() =>
        {
            try
            {
                reader = new MediaFoundationReader(resourceUrl.AbsoluteUri);
                output = new WaveOutEvent();
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                output.PlaybackStopped += (_, args) =>
                {
                    if (args.Exception is null) completion.TrySetResult();
                    else completion.TrySetException(args.Exception);
                };
                output.Init(reader);
                Completion = completion.Task;
                output.Play();
            }
            catch
            {
                Stop();
                throw;
            }
        });
    }

    public void Stop()
    {
        output?.Stop();
        output?.Dispose();
        output = null;
        reader?.Dispose();
        reader = null;
    }

    public void Dispose() => Stop();
}

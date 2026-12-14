using System.Runtime.Versioning;
using NasAmp.Media;
using NAudio.Wave;

namespace NasAmp.Playback;

[SupportedOSPlatform("windows")]
public sealed class WindowsAudioPlayer : IPlaybackTarget
{
    private MediaFoundationReader? reader;
    private WaveOutEvent? output;

    public Task Completion { get; private set; } = Task.CompletedTask;
    public AudioPlaybackState State => output?.PlaybackState switch
    {
        PlaybackState.Playing => AudioPlaybackState.Playing,
        PlaybackState.Paused => AudioPlaybackState.Paused,
        _ => AudioPlaybackState.Stopped
    };

    public TimeSpan CurrentTime => reader?.CurrentTime ?? TimeSpan.Zero;

    public TimeSpan? TotalTime
    {
        get
        {
            var duration = reader?.TotalTime ?? TimeSpan.Zero;
            return duration > TimeSpan.Zero ? duration : null;
        }
    }

    public float Volume
    {
        get => output?.Volume ?? 1f;
        set
        {
            if (output is not null)
                output.Volume = Math.Clamp(value, 0f, 1f);
        }
    }

    public async Task PlayAsync(AudioTrack track)
    {
        Stop();
        await Task.Run(() =>
        {
            try
            {
                reader = new MediaFoundationReader(track.ResourceUrl.AbsoluteUri);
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

    public void Pause() => output?.Pause();

    public void Resume() => output?.Play();

    public void Seek(TimeSpan position)
    {
        if (reader is null)
            return;

        var maximum = TotalTime ?? TimeSpan.MaxValue;
        reader.CurrentTime = new TimeSpan(Math.Clamp(position.Ticks, 0, maximum.Ticks));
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

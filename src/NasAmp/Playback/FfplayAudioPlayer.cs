using System.Diagnostics;
using NasAmp.Media;

namespace NasAmp.Playback;

public sealed class FfplayAudioPlayer : IPlaybackTarget,
    IAsyncPlaybackTargetControls,
    IAsyncPlaybackTargetVolume
{
    private readonly SemaphoreSlim controlLock = new(1, 1);
    private readonly string executableName;
    private readonly string? executablePath;
    private Process? process;
    private AudioTrack? track;
    private TaskCompletionSource completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Stopwatch playbackClock = new();
    private TimeSpan positionOffset;
    private AudioPlaybackState state;
    private long generation;
    private float volume = 1f;
    private bool muted;
    private bool disposed;

    public FfplayAudioPlayer(string executableName = "ffplay")
    {
        this.executableName = executableName;
        executablePath = FindExecutable(executableName);
    }

    public Task Completion => completion.Task;
    public AudioPlaybackState State => state;
    public TimeSpan CurrentTime => positionOffset + playbackClock.Elapsed;
    public TimeSpan? TotalTime => null;
    public float Volume
    {
        get => volume;
        set => volume = Math.Clamp(value, 0f, 1f);
    }
    public float? ReceiverVolume => volume;
    public bool? ReceiverMuted => muted;

    public async Task PlayAsync(AudioTrack track)
    {
        await controlLock.WaitAsync();
        try
        {
            ThrowIfDisposed();
            if (executablePath is null)
                throw new NotSupportedException(
                    $"Local playback requires {executableName}, which was not found on PATH.");

            var nextCompletion =
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = nextCompletion;
            await StopProcessCoreAsync();
            this.track = track;
            StartProcess(track, TimeSpan.Zero, nextCompletion);
        }
        finally
        {
            controlLock.Release();
        }
    }

    public void Pause() => PauseAsync().GetAwaiter().GetResult();

    public void Resume() => ResumeAsync().GetAwaiter().GetResult();

    public void Seek(TimeSpan position) =>
        SeekAsync(position).GetAwaiter().GetResult();

    public void Stop() => StopAsync().GetAwaiter().GetResult();

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            if (state != AudioPlaybackState.Playing || process is null)
                return;

            await SignalProcessAsync(process, "STOP", cancellationToken);
            playbackClock.Stop();
            state = AudioPlaybackState.Paused;
        }
        finally
        {
            controlLock.Release();
        }
    }

    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            if (state != AudioPlaybackState.Paused || process is null)
                return;

            await SignalProcessAsync(process, "CONT", cancellationToken);
            playbackClock.Start();
            state = AudioPlaybackState.Playing;
        }
        finally
        {
            controlLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            await StopProcessCoreAsync(cancellationToken);
            track = null;
            completion.TrySetResult();
        }
        finally
        {
            controlLock.Release();
        }
    }

    public async Task SeekAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            if (track is null)
                return;

            await RestartAsync(position < TimeSpan.Zero ? TimeSpan.Zero : position,
                cancellationToken);
        }
        finally
        {
            controlLock.Release();
        }
    }

    public async Task SetVolumeAsync(
        float level,
        CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            var nextVolume = Math.Clamp(level, 0f, 1f);
            if (Math.Abs(volume - nextVolume) <= 0.001f)
                return;

            volume = nextVolume;
            if (track is not null
                && state != AudioPlaybackState.Stopped)
                await RestartAsync(CurrentTime, cancellationToken);
        }
        finally
        {
            controlLock.Release();
        }
    }

    public async Task SetMutedAsync(
        bool muted,
        CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            if (this.muted == muted)
                return;

            this.muted = muted;
            if (track is not null && state != AudioPlaybackState.Stopped)
                await RestartAsync(CurrentTime, cancellationToken);
        }
        finally
        {
            controlLock.Release();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        StopAsync().GetAwaiter().GetResult();
        controlLock.Dispose();
    }

    public static IReadOnlyList<string> BuildArguments(
        AudioTrack track,
        TimeSpan position,
        float volume)
    {
        return
        [
            "-nodisp",
            "-autoexit",
            "-vn",
            "-loglevel",
            "error",
            "-ss",
            position.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-volume",
            Math.Clamp((int)Math.Round(volume * 100), 0, 100).ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            track.ResourceUrl.AbsoluteUri
        ];
    }

    private async Task RestartAsync(
        TimeSpan position,
        CancellationToken cancellationToken)
    {
        if (track is null || executablePath is null)
            return;

        var wasPaused = state == AudioPlaybackState.Paused;
        var activeTrack = track;
        var nextCompletion =
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completion = nextCompletion;
        await StopProcessCoreAsync(cancellationToken);
        StartProcess(activeTrack, position, nextCompletion);
        if (wasPaused)
            await SignalProcessAsync(process!, "STOP", cancellationToken);
        if (wasPaused)
        {
            playbackClock.Stop();
            state = AudioPlaybackState.Paused;
        }
    }

    private void StartProcess(
        AudioTrack activeTrack,
        TimeSpan position,
        TaskCompletionSource activeCompletion)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in BuildArguments(
            activeTrack,
            position,
            muted ? 0f : volume))
            startInfo.ArgumentList.Add(argument);

        var started = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        try
        {
            if (!started.Start())
                throw new IOException($"Failed to start {executableName}.");

            process = started;
            generation++;
            var currentGeneration = generation;
            positionOffset = position;
            playbackClock = Stopwatch.StartNew();
            state = AudioPlaybackState.Playing;
            _ = MonitorProcessAsync(
                started,
                currentGeneration,
                activeCompletion);
        }
        catch
        {
            started.Dispose();
            process = null;
            state = AudioPlaybackState.Stopped;
            activeCompletion.TrySetResult();
            throw;
        }
    }

    private async Task MonitorProcessAsync(
        Process activeProcess,
        long activeGeneration,
        TaskCompletionSource activeCompletion)
    {
        var error = new List<string>();
        activeProcess.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                error.Add(args.Data);
        };
        activeProcess.BeginErrorReadLine();
        await activeProcess.WaitForExitAsync();

        if (generation != activeGeneration)
            return;

        playbackClock.Stop();
        state = AudioPlaybackState.Stopped;
        process = null;
        try
        {
            if (activeProcess.ExitCode == 0)
                activeCompletion.TrySetResult();
            else
                activeCompletion.TrySetException(new IOException(
                    $"{executableName} exited with code {activeProcess.ExitCode}: " +
                    string.Join(" ", error.TakeLast(3))));
        }
        finally
        {
            activeProcess.Dispose();
        }
    }

    private async Task StopProcessCoreAsync(
        CancellationToken cancellationToken = default)
    {
        generation++;
        var activeProcess = process;
        process = null;
        playbackClock.Stop();
        playbackClock.Reset();
        state = AudioPlaybackState.Stopped;
        if (activeProcess is null)
            return;

        try
        {
            if (!activeProcess.HasExited)
                activeProcess.Kill(entireProcessTree: true);
            await activeProcess.WaitForExitAsync(cancellationToken);
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            activeProcess.Dispose();
        }
    }

    private static async Task SignalProcessAsync(
        Process activeProcess,
        string signal,
        CancellationToken cancellationToken)
    {
        using var signalProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "kill",
            ArgumentList =
            {
                $"-{signal}",
                activeProcess.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            },
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to control local playback.");
        await signalProcess.WaitForExitAsync(cancellationToken);
        if (signalProcess.ExitCode != 0)
            throw new InvalidOperationException(
                $"Failed to send {signal} to local playback.");
    }

    private static string? FindExecutable(string name)
    {
        if (Path.IsPathRooted(name))
            return File.Exists(name) ? name : null;

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;

        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }
}

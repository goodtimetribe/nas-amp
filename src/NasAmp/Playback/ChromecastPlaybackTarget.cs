using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Nodes;
using NasAmp.Cast;
using NasAmp.Media;

namespace NasAmp.Playback;

public sealed class ChromecastPlaybackTarget :
    IPlaybackTarget,
    IPlaybackTargetDiagnostics,
    IAsyncPlaybackTargetControls,
    IAsyncPlaybackTargetVolume,
    IPlaybackCompletionInfo
{
    public ChromecastPlaybackTarget(
        string deviceId,
        string friendlyName,
        string? modelName,
        string? hostname,
        IReadOnlyList<IPAddress> addresses,
        int port,
        ICastTransportFactory? transportFactory = null,
        Action<string>? log = null,
        ILocalMediaServer? mediaServer = null,
        ICastLocalAddressSelector? addressSelector = null)
    {
        DeviceId = deviceId;
        FriendlyName = friendlyName;
        ModelName = modelName;
        Hostname = hostname;
        Addresses = addresses.ToList().AsReadOnly();
        Port = port;
        this.transportFactory = transportFactory;
        writeLog = log ?? (_ => { });
        this.mediaServer = mediaServer;
        this.addressSelector = addressSelector ?? new RouteCastLocalAddressSelector();
    }

    public string DeviceId { get; }
    public string FriendlyName { get; }
    public string? ModelName { get; }
    public string? Hostname { get; }
    public IReadOnlyList<IPAddress> Addresses { get; }
    public int Port { get; }
    public CastEndpoint Endpoint =>
        CastEndpoint.FromDiscovery(Hostname, Addresses, Port, DeviceId);

    public CastReceiverSession CreateReceiverSession(
        ICastTransportFactory transportFactory,
        Action<string>? log = null,
        TimeSpan? heartbeatInterval = null) =>
        new(Endpoint, transportFactory, log, heartbeatInterval);

    public Task Completion => completion?.Task ?? Task.CompletedTask;
    public AudioPlaybackState State => state;
    public TimeSpan CurrentTime => currentTime;
    public TimeSpan? TotalTime => null;
    public float Volume
    {
        get => receiverVolume ?? requestedVolume;
        set => requestedVolume = Math.Clamp(value, 0f, 1f);
    }
    public float? ReceiverVolume => receiverVolume;
    public bool? ReceiverMuted => receiverMuted;
    public bool CompletedNaturally => naturalCompletionClaimed;
    public long PlaybackGeneration => playbackGeneration;

    public async Task PlayAsync(AudioTrack track)
    {
        await controlLock.WaitAsync();
        try
        {
            writeLog(
                $"Cast playback requested: target={FriendlyName}");
            if (activeSession is not null)
            {
                await LoadOnExistingSessionAsync(track);
                return;
            }
            if (activeMediaSessionId is not null)
                await StopActiveMediaAsync(CancellationToken.None);

            if (transportFactory is null)
                throw new InvalidOperationException("Cast playback is not configured.");
            if (mediaServer is null)
                throw new InvalidOperationException("Cast media serving is not configured.");

            var contentType = GetContentType(track.ResourceUrl);
            var receiverAddress = Endpoint.ConnectionAddresses
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
                ?? Endpoint.ConnectionAddresses.FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"Cast target {FriendlyName} has no resolved connection address.");
            var localAddress = addressSelector.SelectAddress(receiverAddress);
            var registration = mediaServer.Register(track.ResourceUrl, contentType);
            CastReceiverSession? newSession = null;
            try
            {
                await mediaServer.StartAsync(localAddress);
                var mediaUrl = mediaServer.GetMediaUrl(registration.Id);
                writeLog(
                    $"Media advertisement address selected: receiver={receiverAddress}; " +
                    $"local={localAddress}");
                writeLog($"Cast media URL prepared: {mediaUrl}");

                newSession = new CastReceiverSession(Endpoint, transportFactory, writeLog);
                await newSession.ConnectAsync();
                newSession.ReceiverStatusReceived += OnReceiverStatusReceived;
                newSession.Disconnected += OnDisconnected;
                await newSession.EnsureDefaultMediaReceiverAsync();
                newSession.MediaStatusReceived += OnMediaStatusReceived;
                loadingContentId = mediaUrl.AbsoluteUri;
                var status = await newSession.LoadAsync(
                    mediaUrl,
                    contentType,
                    track.Title,
                    track.Artist,
                    track.Album);

                activeSession = newSession;
                activeRegistration = registration;
                activeMediaSessionId = status.MediaSessionId;
                currentContentId = mediaUrl.AbsoluteUri;
                loadingContentId = null;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                playbackGeneration++;
                naturalCompletionClaimed = false;
                explicitStopRequested = false;
                lastCompletedMediaSessionId = null;
                state = ParsePlaybackState(status.PlayerState);
                currentTime = TimeSpan.FromSeconds(Math.Max(0, status.CurrentTime ?? 0));
                writeLog($"Cast playback started: target={FriendlyName}");
                newSession = null;
            }
            catch
            {
                if (newSession is not null)
                    await newSession.DisposeAsync();
                mediaServer.Release(registration.Id);
                throw;
            }
        }
        finally
        {
            controlLock.Release();
        }
    }

    private async Task LoadOnExistingSessionAsync(AudioTrack track)
    {
            if (mediaServer is null || activeSession is null)
                throw new InvalidOperationException("Cast playback session is not configured.");

            var contentType = GetContentType(track.ResourceUrl);
            var registration = mediaServer.Register(track.ResourceUrl, contentType);
            var oldRegistration = activeRegistration;
            try
            {
                var receiverAddress = Endpoint.ConnectionAddresses
                    .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
                    ?? Endpoint.ConnectionAddresses.FirstOrDefault()
                    ?? throw new InvalidOperationException(
                        $"Cast target {FriendlyName} has no resolved connection address.");
                var localAddress = addressSelector.SelectAddress(receiverAddress);
                await mediaServer.StartAsync(localAddress);
                var mediaUrl = mediaServer.GetMediaUrl(registration.Id);
                loadingContentId = mediaUrl.AbsoluteUri;
                writeLog(
                    $"Cast queue LOAD prepared: target={FriendlyName}; " +
                    $"contentType={contentType}");
                writeLog(
                    $"Cast next-track LOAD sent: generation={playbackGeneration + 1}");
                var status = await activeSession.LoadAsync(
                    mediaUrl,
                    contentType,
                    track.Title,
                    track.Artist,
                    track.Album);

                activeRegistration = registration;
                activeMediaSessionId = status.MediaSessionId;
                currentContentId = mediaUrl.AbsoluteUri;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                playbackGeneration++;
                naturalCompletionClaimed = false;
                explicitStopRequested = false;
                lastCompletedMediaSessionId = null;
                state = ParsePlaybackState(status.PlayerState);
                currentTime = TimeSpan.FromSeconds(Math.Max(0, status.CurrentTime ?? 0));
                writeLog(
                    $"Cast queue LOAD accepted: generation={playbackGeneration}; " +
                    $"mediaSessionId={status.MediaSessionId}");

                if (oldRegistration is not null
                    && !ReferenceEquals(oldRegistration, registration))
                {
                    mediaServer.Release(oldRegistration.Id);
                    writeLog($"Media registration released: id={oldRegistration.Id}");
                }
            }
            catch
            {
                mediaServer.Release(registration.Id);
                throw;
            }
            finally
            {
                loadingContentId = null;
            }
        }

    public void Pause() => _ = RunControlAsync(PauseAsync);

    public void Resume() => _ = RunControlAsync(ResumeAsync);

    public void Seek(TimeSpan position) => _ = RunControlAsync(
        cancellationToken => SeekAsync(position, cancellationToken));

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            EnsureActiveMedia();
            if (state == AudioPlaybackState.Paused)
                return;

            var mediaSessionId = activeMediaSessionId!.Value;
            writeLog(
                $"Cast PAUSE requested: target={FriendlyName}; " +
                $"mediaSessionId={mediaSessionId}");
            var waiter = BeginStatusWait(mediaSessionId,
                status => string.Equals(status.PlayerState, "PAUSED",
                    StringComparison.OrdinalIgnoreCase));
            await activeSession!.SendMediaCommandAsync(new JsonObject
            {
                ["type"] = "PAUSE",
                ["mediaSessionId"] = mediaSessionId
            }, cancellationToken);
            writeLog("Cast PAUSE sent");
            await WaitForStatusAsync(waiter, cancellationToken);
            writeLog($"Cast playback paused: target={FriendlyName}");
        }
        catch (Exception ex)
        {
            ClearPendingStatusWait();
            if (ex is IOException or TimeoutException)
                await StopCoreAsync();
            throw;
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
            EnsureActiveMedia();
            if (state == AudioPlaybackState.Playing)
                return;

            var mediaSessionId = activeMediaSessionId!.Value;
            writeLog(
                $"Cast PLAY requested: target={FriendlyName}; " +
                $"mediaSessionId={mediaSessionId}");
            var waiter = BeginStatusWait(mediaSessionId,
                status => string.Equals(status.PlayerState, "PLAYING",
                    StringComparison.OrdinalIgnoreCase));
            await activeSession!.SendMediaCommandAsync(new JsonObject
            {
                ["type"] = "PLAY",
                ["mediaSessionId"] = mediaSessionId
            }, cancellationToken);
            writeLog("Cast PLAY sent");
            await WaitForStatusAsync(waiter, cancellationToken);
            writeLog($"Cast playback resumed: target={FriendlyName}");
        }
        catch (Exception ex)
        {
            ClearPendingStatusWait();
            if (ex is IOException or TimeoutException)
                await StopCoreAsync();
            throw;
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
            EnsureActiveMedia();
            var targetPosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            var mediaSessionId = activeMediaSessionId!.Value;
            var wasPaused = state == AudioPlaybackState.Paused;
            writeLog(
                $"Cast SEEK requested: from={currentTime.TotalSeconds:0.##}; " +
                $"to={targetPosition.TotalSeconds:0.##}; mediaSessionId={mediaSessionId}");
            var waiter = BeginStatusWait(mediaSessionId,
                status => status.CurrentTime is { } current
                    && Math.Abs(current - targetPosition.TotalSeconds) < 1.0);
            await activeSession!.SendMediaCommandAsync(new JsonObject
            {
                ["type"] = "SEEK",
                ["mediaSessionId"] = mediaSessionId,
                ["currentTime"] = targetPosition.TotalSeconds,
                ["resumeState"] = wasPaused ? "PAUSE" : "PLAYBACK"
            }, cancellationToken);
            writeLog("Cast SEEK sent");
            await WaitForStatusAsync(waiter, cancellationToken);
            writeLog($"Cast seek completed: target={FriendlyName}");
        }
        catch (Exception ex)
        {
            ClearPendingStatusWait();
            if (ex is IOException or TimeoutException)
                await StopCoreAsync();
            throw;
        }
        finally
        {
            controlLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        explicitStopRequested = true;
        await controlLock.WaitAsync(cancellationToken);
        try
        {
            await StopActiveMediaAsync(cancellationToken);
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
            EnsureReceiverSession();
            var normalizedLevel = Math.Clamp(level, 0f, 1f);
            writeLog(
                $"Cast volume requested: target={FriendlyName}; level={normalizedLevel:0.##}");
            var status = await activeSession!.SetVolumeAsync(
                normalizedLevel,
                cancellationToken: cancellationToken);
            ApplyReceiverStatus(status);
            writeLog(
                $"Cast volume updated: target={FriendlyName}; " +
                $"level={FormatReceiverVolume()}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            await StopCoreAsync();
            throw;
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
            EnsureReceiverSession();
            writeLog(
                $"Cast mute requested: target={FriendlyName}; muted={muted}");
            var status = await activeSession!.SetVolumeAsync(
                muted: muted,
                cancellationToken: cancellationToken);
            ApplyReceiverStatus(status);
            writeLog(
                $"Cast mute updated: target={FriendlyName}; " +
                $"muted={FormatReceiverMuted()}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            await StopCoreAsync();
            throw;
        }
        finally
        {
            controlLock.Release();
        }
    }

    public void Stop()
    {
        _ = RunControlAsync(StopAsync);
    }

    public void Dispose()
    {
        Stop();
    }

    public async Task<PlaybackTargetDiagnosticResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        if (transportFactory is null)
            return new(false, "Cast connection diagnostics are not configured.");

        try
        {
            writeLog(
                $"Cast connection requested: target={FriendlyName}; " +
                $"mdnsHost={Endpoint.MdnsHost}; addresses=[{string.Join(",", Endpoint.ConnectionAddresses)}]; " +
                $"port={Endpoint.Port}");
            await using var session = CreateReceiverSession(transportFactory, writeLog);
            await session.ConnectAsync(cancellationToken);
            var status = await session.GetStatusAsync(cancellationToken);
            return new(
                true,
                $"Connection successful: {FriendlyName}. " +
                $"Volume: {FormatPercentage(status.VolumeLevel)} Muted: {FormatMuted(status.IsMuted)}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
            or SocketException or AuthenticationException or TimeoutException)
        {
            return new(false, $"Cast connection failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Cast connection timed out.");
        }
    }

    public async Task<PlaybackTargetDiagnosticResult> EnsureSessionAsync(
        CancellationToken cancellationToken = default)
    {
        if (transportFactory is null)
            return new(false, "Cast receiver-session diagnostics are not configured.");

        try
        {
            writeLog(
                $"Cast receiver-session requested: target={FriendlyName}; " +
                $"mdnsHost={Endpoint.MdnsHost}; addresses=[{string.Join(",", Endpoint.ConnectionAddresses)}]; " +
                $"port={Endpoint.Port}");
            await using var session = CreateReceiverSession(transportFactory, writeLog);
            await session.ConnectAsync(cancellationToken);
            var application = await session.EnsureDefaultMediaReceiverAsync(cancellationToken);
            return new(
                true,
                $"Cast session ready: {FriendlyName}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
            or SocketException or AuthenticationException or TimeoutException
            or InvalidDataException)
        {
            return new(false, $"Cast receiver session failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Cast receiver-session request timed out.");
        }
    }

    public static string GetContentType(Uri resourceUrl) =>
        Path.GetExtension(resourceUrl.AbsolutePath).ToLowerInvariant() switch
        {
            ".mp3" => "audio/mpeg",
            ".m4a" or ".mp4" => "audio/mp4",
            ".aac" => "audio/aac",
            ".wav" => "audio/wav",
            ".flac" => "audio/flac",
            _ => throw new NotSupportedException(
                $"Chromecast playback does not support the audio format in '{resourceUrl.AbsolutePath}'.")
        };

    private void OnMediaStatusReceived(CastMediaStatus status)
    {
        if (loadingContentId is not null)
            return;
        if (activeMediaSessionId is null)
        {
            if (naturalCompletionClaimed
                && string.Equals(status.PlayerState, "IDLE",
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(status.IdleReason, "FINISHED",
                    StringComparison.OrdinalIgnoreCase)
                && (status.MediaSessionId is null
                    || lastCompletedMediaSessionId == status.MediaSessionId))
                writeLog(
                    $"Cast duplicate completion ignored: generation={playbackGeneration}");
            return;
        }
        if (status.MediaSessionId is { } reportedMediaSessionId
            && reportedMediaSessionId != activeMediaSessionId)
        {
            writeLog(
                $"Cast stale MEDIA_STATUS ignored: " +
                $"reportedMediaSessionId={reportedMediaSessionId}; " +
                $"activeMediaSessionId={activeMediaSessionId}");
            return;
        }
        if (status.ContentId is not null
            && currentContentId is not null
            && !string.Equals(status.ContentId, currentContentId,
                StringComparison.Ordinal))
        {
            writeLog(
                $"Cast stale MEDIA_STATUS ignored: contentId={status.ContentId}");
            return;
        }

        currentTime = TimeSpan.FromSeconds(Math.Max(0, status.CurrentTime ?? 0));
        state = ParsePlaybackState(status.PlayerState);
        if (pendingStatusWaiter is { } waiter
            && (status.MediaSessionId is null
                || waiter.MediaSessionId == status.MediaSessionId)
            && waiter.Predicate(status))
            waiter.Completion.TrySetResult(status);

        if (state == AudioPlaybackState.Stopped)
        {
            if (string.Equals(status.IdleReason, "FINISHED",
                    StringComparison.OrdinalIgnoreCase))
            {
                if (explicitStopRequested)
                {
                    writeLog(
                        $"Cast automatic advancement suppressed: " +
                        $"reason=explicit-stop; generation={playbackGeneration}");
                    completion?.TrySetResult();
                    _ = StopCoreAsync();
                    return;
                }
                if (!TryClaimNaturalCompletion(status))
                    return;

                ReleaseMediaRegistration();
                completion?.TrySetResult();
                FailPendingStatusWait(
                    new InvalidOperationException("Cast media completed."));
                return;
            }

            completion?.TrySetResult();
            _ = StopCoreAsync();
        }
    }

    private bool TryClaimNaturalCompletion(CastMediaStatus status)
    {
        if (naturalCompletionClaimed)
        {
            writeLog(
                $"Cast duplicate completion ignored: generation={playbackGeneration}");
            return false;
        }

        naturalCompletionClaimed = true;
        lastCompletedMediaSessionId = status.MediaSessionId ?? activeMediaSessionId;
        writeLog(
            $"Cast track completed: target={FriendlyName}; " +
            $"generation={playbackGeneration}; " +
            $"mediaSessionId={lastCompletedMediaSessionId}; reason=FINISHED");
        return true;
    }

    private void ReleaseMediaRegistration()
    {
        var registration = Interlocked.Exchange(ref activeRegistration, null);
        if (registration is not null)
        {
            mediaServer?.Release(registration.Id);
            writeLog($"Media registration released: id={registration.Id}");
        }
        activeMediaSessionId = null;
        currentContentId = null;
        state = AudioPlaybackState.Stopped;
    }

    private void FailPendingStatusWait(Exception exception)
    {
        pendingStatusWaiter?.Completion.TrySetException(exception);
        ClearPendingStatusWait();
    }

    private async Task StopCoreAsync()
    {
        var session = Interlocked.Exchange(ref activeSession, null);
        var registration = Interlocked.Exchange(ref activeRegistration, null);
        if (session is not null)
        {
            session.Disconnected -= OnDisconnected;
            session.ReceiverStatusReceived -= OnReceiverStatusReceived;
            session.MediaStatusReceived -= OnMediaStatusReceived;
            try { await session.DisposeAsync(); }
            catch (Exception ex) { writeLog($"Cast playback cleanup failed: {ex.Message}"); }
        }
        if (registration is not null)
            mediaServer?.Release(registration.Id);
        activeMediaSessionId = null;
        currentContentId = null;
        loadingContentId = null;
        ClearPendingStatusWait();
        state = AudioPlaybackState.Stopped;
        completion?.TrySetResult();
    }

    private async Task StopActiveMediaAsync(CancellationToken cancellationToken)
    {
        if (activeSession is null || activeMediaSessionId is null)
        {
            await StopCoreAsync();
            return;
        }

        var mediaSessionId = activeMediaSessionId.Value;
        writeLog(
            $"Cast STOP requested: target={FriendlyName}; " +
            $"mediaSessionId={mediaSessionId}");
        var waiter = BeginStatusWait(mediaSessionId,
            status => string.Equals(status.PlayerState, "IDLE",
                StringComparison.OrdinalIgnoreCase));
        try
        {
            await activeSession.SendMediaCommandAsync(new JsonObject
            {
                ["type"] = "STOP",
                ["mediaSessionId"] = mediaSessionId
            }, cancellationToken);
            writeLog("Cast STOP sent");
            await WaitForStatusAsync(waiter, cancellationToken);
            writeLog($"Cast playback stopped: target={FriendlyName}");
        }
        finally
        {
            await StopCoreAsync();
        }
    }

    private void EnsureActiveMedia()
    {
        if (activeSession is null || activeMediaSessionId is null)
            throw new InvalidOperationException("No active Cast media session.");
    }

    private void EnsureReceiverSession()
    {
        if (activeSession is null)
            throw new InvalidOperationException("No active Cast receiver session.");
    }

    private void OnReceiverStatusReceived(CastReceiverStatus status) =>
        ApplyReceiverStatus(status);

    private void OnDisconnected(Exception exception)
    {
        writeLog(
            $"Cast playback disconnected: target={FriendlyName}; " +
            $"reason={exception.Message}");
        completion?.TrySetResult();
        _ = StopCoreAsync();
    }

    private void ApplyReceiverStatus(CastReceiverStatus status)
    {
        if (status.VolumeLevel is { } level)
            receiverVolume = Math.Clamp(level, 0f, 1f);
        if (status.IsMuted is { } muted)
            receiverMuted = muted;
    }

    private string FormatReceiverVolume() =>
        receiverVolume is { } level ? $"{level:0.##}" : "(missing)";

    private string FormatReceiverMuted() =>
        receiverMuted?.ToString() ?? "(missing)";

    private TaskCompletionSource<CastMediaStatus> BeginStatusWait(
        int mediaSessionId,
        Func<CastMediaStatus, bool> predicate)
    {
        if (pendingStatusWaiter is not null)
            throw new InvalidOperationException("Another Cast media control is already pending.");

        var completion = new TaskCompletionSource<CastMediaStatus>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pendingStatusWaiter = new PendingStatusWait(mediaSessionId, predicate, completion);
        return completion;
    }

    private void ClearPendingStatusWait()
    {
        pendingStatusWaiter = null;
    }

    private async Task<CastMediaStatus> WaitForStatusAsync(
        TaskCompletionSource<CastMediaStatus> completion,
        CancellationToken cancellationToken)
    {
        try
        {
            return await completion.Task.WaitAsync(CommandTimeout, cancellationToken);
        }
        finally
        {
            if (pendingStatusWaiter?.Completion == completion)
                pendingStatusWaiter = null;
        }
    }

    private async Task RunControlAsync(
        Func<CancellationToken, Task> control,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await control(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
            or TimeoutException or InvalidDataException or OperationCanceledException)
        {
            writeLog($"Cast playback control failed: {ex.Message}");
        }
    }

    private static AudioPlaybackState ParsePlaybackState(string? playerState) =>
        playerState?.ToUpperInvariant() switch
        {
            "PAUSED" => AudioPlaybackState.Paused,
            "BUFFERING" or "PLAYING" => AudioPlaybackState.Playing,
            _ => AudioPlaybackState.Stopped
        };

    private static string FormatPercentage(float? value) =>
        value is { } level ? $"{Math.Round(level * 100):0}%" : "(missing)";

    private static string FormatMuted(bool? value) =>
        value switch
        {
            true => "Yes",
            false => "No",
            _ => "(missing)"
        };

    private readonly ICastTransportFactory? transportFactory;
    private readonly Action<string> writeLog;
    private readonly ILocalMediaServer? mediaServer;
    private readonly ICastLocalAddressSelector addressSelector;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim controlLock = new(1, 1);
    private CastReceiverSession? activeSession;
    private LocalMediaRegistration? activeRegistration;
    private int? activeMediaSessionId;
    private string? currentContentId;
    private string? loadingContentId;
    private PendingStatusWait? pendingStatusWaiter;
    private TaskCompletionSource? completion;
    private AudioPlaybackState state = AudioPlaybackState.Stopped;
    private TimeSpan currentTime;
    private float requestedVolume = 1f;
    private float? receiverVolume;
    private bool? receiverMuted;
    private long playbackGeneration;
    private bool naturalCompletionClaimed;
    private bool explicitStopRequested;
    private int? lastCompletedMediaSessionId;

    private sealed record PendingStatusWait(
        int MediaSessionId,
        Func<CastMediaStatus, bool> Predicate,
        TaskCompletionSource<CastMediaStatus> Completion);
}

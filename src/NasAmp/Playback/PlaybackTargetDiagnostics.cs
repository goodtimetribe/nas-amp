namespace NasAmp.Playback;

public sealed record PlaybackTargetDiagnosticResult(
    bool Succeeded,
    string Message);

public interface IPlaybackTargetDiagnostics
{
    Task<PlaybackTargetDiagnosticResult> TestConnectionAsync(
        CancellationToken cancellationToken = default);

    Task<PlaybackTargetDiagnosticResult> EnsureSessionAsync(
        CancellationToken cancellationToken = default);
}

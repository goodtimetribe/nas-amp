namespace NasAmp.Playback;

public sealed class LocalPlaybackTargetFactory
{
    public PlaybackTargetInfo Create()
    {
        if (OperatingSystem.IsWindows())
            return CreateWindowsTarget();
        if (OperatingSystem.IsLinux())
            return CreateFfplayTarget();
        if (OperatingSystem.IsMacOS())
            return CreateFfplayTarget();

        throw new PlatformNotSupportedException(
            "NasAmp local playback supports Windows, Linux, and macOS.");
    }

    private static PlaybackTargetInfo CreateWindowsTarget()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows playback requires Windows.");

        return new PlaybackTargetInfo(
            PlaybackTargetCatalog.LocalTargetId,
            "Local playback (Windows Media Foundation)",
            new WindowsAudioPlayer());
    }

    private static PlaybackTargetInfo CreateFfplayTarget()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("ffplay playback requires Linux or macOS.");

        return new PlaybackTargetInfo(
            PlaybackTargetCatalog.LocalTargetId,
            "Local playback (ffplay)",
            new FfplayAudioPlayer());
    }
}

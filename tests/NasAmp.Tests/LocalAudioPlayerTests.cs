using NasAmp.Media;
using NasAmp.Playback;
using Xunit;

namespace NasAmp.Tests;

public sealed class LocalAudioPlayerTests
{
    [Fact]
    public void FactoryCreatesAPlayerForTheCurrentPlatform()
    {
        if (!OperatingSystem.IsWindows()
            && !OperatingSystem.IsLinux()
            && !OperatingSystem.IsMacOS())
            return;

        var target = new LocalPlaybackTargetFactory().Create();
        using var player = target.Target;

        Assert.Equal(PlaybackTargetCatalog.LocalTargetId, target.Id);
        if (OperatingSystem.IsWindows())
            Assert.IsType<WindowsAudioPlayer>(target.Target);
        else
            Assert.IsType<FfplayAudioPlayer>(target.Target);
    }

    [Fact]
    public void FfplayArgumentsAreCultureInvariantAndVolumeBounded()
    {
        var track = new AudioTrack(
            "track",
            "Track",
            new Uri("https://example.test/album/audio.mp3?token=a%20b"));

        var arguments = FfplayAudioPlayer.BuildArguments(
            track,
            TimeSpan.FromSeconds(12.345),
            1.5f);

        Assert.Equal("-nodisp", arguments[0]);
        Assert.Equal("12.345", arguments[6]);
        Assert.Equal("100", arguments[8]);
        Assert.Equal(track.ResourceUrl.AbsoluteUri, arguments[9]);
    }

    [Fact]
    public async Task FfplayReportsMissingExecutableAtPlaybackTime()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(),
            $"nasamp-missing-{Guid.NewGuid():N}");
        using var player = new FfplayAudioPlayer(missingPath);
        var track = new AudioTrack(
            "track",
            "Track",
            new Uri("https://example.test/audio.mp3"));

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => player.PlayAsync(track));

        Assert.Contains("was not found on PATH", error.Message);
    }
}

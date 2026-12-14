using NasAmp.Media;
using NasAmp.Playback;
using Xunit;

namespace NasAmp.Tests;

public sealed class PlaybackTargetCatalogTests
{
    [Fact]
    public void LocalTargetIsAvailableAndDefault()
    {
        var local = new RecordingTarget();
        var other = new RecordingTarget();
        var catalog = new PlaybackTargetCatalog(
        [
            new PlaybackTargetInfo("remote", "Remote", other),
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local)
        ]);

        Assert.Contains(catalog.Available, target => target.Target == local);
        Assert.Same(local, catalog.CurrentTarget);
    }

    [Fact]
    public void SelectingTargetChangesCurrentTarget()
    {
        var local = new RecordingTarget();
        var other = new RecordingTarget();
        var catalog = new PlaybackTargetCatalog(
        [
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local),
            new PlaybackTargetInfo("remote", "Remote", other)
        ]);

        Assert.True(catalog.Select("remote"));

        Assert.Same(other, catalog.CurrentTarget);
    }

    [Fact]
    public void SelectingCurrentTargetIsANoop()
    {
        var local = new RecordingTarget();
        var catalog = new PlaybackTargetCatalog(
        [
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local)
        ]);

        Assert.True(catalog.Select(PlaybackTargetCatalog.LocalTargetId));

        Assert.Same(local, catalog.CurrentTarget);
        Assert.Equal(0, local.StopCount);
    }

    [Fact]
    public void RefreshingTargetsDoesNotChangeCurrentSelection()
    {
        var local = new RecordingTarget();
        var first = new RecordingTarget();
        var replacement = new RecordingTarget();
        var catalog = new PlaybackTargetCatalog(
        [
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local),
            new PlaybackTargetInfo("remote", "Remote", first)
        ]);

        Assert.True(catalog.Select("remote"));
        catalog.RegisterOrUpdate(new PlaybackTargetInfo("new-device", "New device", replacement));

        Assert.Same(first, catalog.CurrentTarget);
        Assert.Contains(catalog.Available, target => target.Id == "new-device");
        Assert.Empty(replacement.PlayedTracks);
    }

    [Fact]
    public void CatalogRequiresLocalTarget()
    {
        var target = new RecordingTarget();

        Assert.Throws<ArgumentException>(() =>
            new PlaybackTargetCatalog([new PlaybackTargetInfo("remote", "Remote", target)]));
    }

    [Fact]
    public async Task PlaybackCanBeRoutedToSelectedTarget()
    {
        var local = new RecordingTarget();
        var other = new RecordingTarget();
        var catalog = new PlaybackTargetCatalog(
        [
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local),
            new PlaybackTargetInfo("remote", "Remote", other)
        ]);
        var track = new AudioTrack("track", "Track", new Uri("https://example.test/track.mp3"));

        catalog.Select("remote");
        await catalog.CurrentTarget.PlayAsync(track);

        Assert.Empty(local.PlayedTracks);
        Assert.Equal([track], other.PlayedTracks);
    }

    [Fact]
    public void ChangingTargetDoesNotChangeQueue()
    {
        var local = new RecordingTarget();
        var other = new RecordingTarget();
        var first = new AudioTrack("first", "First", new Uri("https://example.test/first.mp3"));
        var second = new AudioTrack("second", "Second", new Uri("https://example.test/second.mp3"));
        var queue = new PlaybackQueue();
        queue.SetCurrent(first, [second]);
        var catalog = new PlaybackTargetCatalog(
        [
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local),
            new PlaybackTargetInfo("remote", "Remote", other)
        ]);

        catalog.Select("remote");

        Assert.Equal(first, queue.Current);
        Assert.Equal([second], queue.Upcoming);
    }

    private sealed class RecordingTarget : IPlaybackTarget
    {
        public List<AudioTrack> PlayedTracks { get; } = [];
        public Task Completion { get; private set; } = Task.CompletedTask;
        public AudioPlaybackState State { get; private set; } = AudioPlaybackState.Stopped;
        public TimeSpan CurrentTime { get; private set; }
        public TimeSpan? TotalTime { get; } = TimeSpan.FromMinutes(3);
        public float Volume { get; set; } = 1f;
        public int StopCount { get; private set; }

        public Task PlayAsync(AudioTrack track)
        {
            PlayedTracks.Add(track);
            State = AudioPlaybackState.Playing;
            Completion = Task.CompletedTask;
            return Task.CompletedTask;
        }

        public void Pause() => State = AudioPlaybackState.Paused;

        public void Resume() => State = AudioPlaybackState.Playing;

        public void Seek(TimeSpan position) => CurrentTime = position;

        public void Stop()
        {
            StopCount++;
            State = AudioPlaybackState.Stopped;
        }

        public void Dispose()
        {
        }
    }
}

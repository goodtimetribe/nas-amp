using NasAmp.Media;
using NasAmp.Playback;
using Xunit;

namespace NasAmp.Tests;

public sealed class PlaybackQueueTests
{
    private static AudioTrack Track(string title) =>
        new(title, title, new Uri($"https://example.test/{title}.mp3"));

    [Fact]
    public void EmptyQueueHasNoCurrentOrUpcomingTracks()
    {
        var queue = new PlaybackQueue();

        Assert.Null(queue.Current);
        Assert.Empty(queue.Upcoming);
        Assert.Null(queue.AdvanceNext());
    }

    [Fact]
    public void AddAndAdvanceTracksSeparatesCurrentFromUpcoming()
    {
        var first = Track("first");
        var second = Track("second");
        var queue = new PlaybackQueue();

        queue.AddRange([first, second]);
        queue.SetCurrent(queue.Upcoming[0], queue.Upcoming.Skip(1));

        Assert.Equal(first, queue.Current);
        Assert.Equal([second], queue.Upcoming);
        Assert.Equal(second, queue.AdvanceNext());
        Assert.Equal(second, queue.Current);
        Assert.Empty(queue.Upcoming);
        Assert.Null(queue.AdvanceNext());
        Assert.Null(queue.Current);
    }

    [Fact]
    public void RemoveAndMoveChangeUpcomingOrder()
    {
        var tracks = new[] { Track("one"), Track("two"), Track("three") };
        var queue = new PlaybackQueue();
        queue.SetCurrent(Track("current"), tracks);

        queue.Move(2, 0);
        queue.RemoveAt(1);

        Assert.Equal([tracks[2], tracks[1]], queue.Upcoming);
    }

    [Fact]
    public void ClearRemovesUpcomingButKeepsCurrent()
    {
        var current = Track("current");
        var queue = new PlaybackQueue();
        queue.SetCurrent(current, [Track("next")]);

        queue.Clear();

        Assert.Equal(current, queue.Current);
        Assert.Empty(queue.Upcoming);
    }

    [Fact]
    public void InsertNextAndInsertAtChangeOnlyUpcomingOrder()
    {
        var current = Track("current");
        var second = Track("second");
        var third = Track("third");
        var insertedNext = Track("inserted-next");
        var insertedAt = Track("inserted-at");
        var queue = new PlaybackQueue();
        queue.SetCurrent(current, [second, third]);

        queue.InsertNext(insertedNext);
        queue.InsertAt(2, insertedAt);

        Assert.Same(current, queue.Current);
        Assert.Equal([insertedNext, second, insertedAt, third], queue.Upcoming);
    }

    [Fact]
    public void IdentityBasedMutationTargetsTheQueuedInstance()
    {
        var first = Track("same");
        var second = Track("same");
        var queue = new PlaybackQueue();
        queue.SetCurrent(Track("current"), [first, second]);

        Assert.True(queue.Remove(second));
        Assert.Equal([first], queue.Upcoming);
        Assert.False(queue.Move(second, -1));
    }

    [Fact]
    public async Task ConcurrentMutationAndAdvanceLeaveOneConsistentNextTrack()
    {
        var current = Track("current");
        var first = Track("first");
        var inserted = Track("inserted");
        var queue = new PlaybackQueue();
        queue.SetCurrent(current, [first]);

        await Task.WhenAll(
            Task.Run(() => queue.InsertNext(inserted)),
            Task.Run(() => queue.AdvanceNext()));

        Assert.True(ReferenceEquals(queue.Current, first)
            || ReferenceEquals(queue.Current, inserted));
        Assert.Single(queue.Upcoming);
        Assert.Contains(queue.Upcoming, track =>
            ReferenceEquals(track, first) || ReferenceEquals(track, inserted));
    }

    [Fact]
    public void AdvanceAndPreviousMoveBetweenHistoryAndUpcoming()
    {
        var first = Track("first");
        var second = Track("second");
        var third = Track("third");
        var queue = new PlaybackQueue();
        queue.SetCurrent(first, [second, third]);

        Assert.Equal(second, queue.AdvanceNext());
        Assert.Equal(third, queue.AdvanceNext());
        Assert.Equal(second, queue.MovePrevious());
        Assert.Equal([third], queue.Upcoming);
    }
}

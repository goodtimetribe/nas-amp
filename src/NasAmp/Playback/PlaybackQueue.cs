using NasAmp.Media;

namespace NasAmp.Playback;

public sealed class PlaybackQueue
{
    private readonly List<AudioTrack> upcoming = [];
    private readonly List<AudioTrack> history = [];

    public AudioTrack? Current { get; private set; }
    public int CurrentIndex => history.Count;

    public IReadOnlyList<AudioTrack> Upcoming => upcoming;

    public void Add(AudioTrack track) => upcoming.Add(track);

    public void AddRange(IEnumerable<AudioTrack> tracks) => upcoming.AddRange(tracks);

    public void SetCurrent(AudioTrack track, IEnumerable<AudioTrack> nextTracks)
    {
        var upcomingTracks = nextTracks.ToList();
        history.Clear();
        upcoming.Clear();
        Current = track;
        upcoming.AddRange(upcomingTracks);
    }

    public AudioTrack? AdvanceNext()
    {
        if (Current is not null)
            history.Add(Current);

        Current = upcoming.Count == 0 ? null : upcoming[0];
        if (upcoming.Count > 0)
            upcoming.RemoveAt(0);

        return Current;
    }

    public AudioTrack? MovePrevious()
    {
        if (history.Count == 0)
            return Current;

        if (Current is not null)
            upcoming.Insert(0, Current);

        Current = history[^1];
        history.RemoveAt(history.Count - 1);
        return Current;
    }

    public void RemoveAt(int index) => upcoming.RemoveAt(index);

    public void Move(int fromIndex, int toIndex)
    {
        var track = upcoming[fromIndex];
        upcoming.RemoveAt(fromIndex);
        upcoming.Insert(toIndex, track);
    }

    public void Clear() => upcoming.Clear();
}

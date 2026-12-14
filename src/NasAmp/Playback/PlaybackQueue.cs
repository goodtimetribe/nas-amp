using NasAmp.Media;

namespace NasAmp.Playback;

public sealed class PlaybackQueue
{
    private readonly List<AudioTrack> upcoming = [];
    private readonly List<AudioTrack> history = [];
    private readonly object sync = new();
    private AudioTrack? current;

    public AudioTrack? Current
    {
        get
        {
            lock (sync)
                return current;
        }
    }

    public int CurrentIndex
    {
        get
        {
            lock (sync)
                return history.Count;
        }
    }

    public IReadOnlyList<AudioTrack> Upcoming
    {
        get
        {
            lock (sync)
                return upcoming.ToList().AsReadOnly();
        }
    }

    public void Add(AudioTrack track)
    {
        lock (sync)
            upcoming.Add(track);
    }

    public void AddRange(IEnumerable<AudioTrack> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        lock (sync)
            upcoming.AddRange(tracks);
    }

    public void InsertNext(AudioTrack track)
    {
        lock (sync)
            upcoming.Insert(0, track);
    }

    public void InsertAt(int index, AudioTrack track)
    {
        lock (sync)
            upcoming.Insert(index, track);
    }

    public void SetCurrent(AudioTrack track, IEnumerable<AudioTrack> nextTracks)
    {
        ArgumentNullException.ThrowIfNull(nextTracks);
        var upcomingTracks = nextTracks.ToList();
        lock (sync)
        {
            history.Clear();
            upcoming.Clear();
            current = track;
            upcoming.AddRange(upcomingTracks);
        }
    }

    public AudioTrack? AdvanceNext()
    {
        lock (sync)
        {
            if (current is not null)
                history.Add(current);

            current = upcoming.Count == 0 ? null : upcoming[0];
            if (upcoming.Count > 0)
                upcoming.RemoveAt(0);

            return current;
        }
    }

    public AudioTrack? MovePrevious()
    {
        lock (sync)
        {
            if (history.Count == 0)
                return current;

            if (current is not null)
                upcoming.Insert(0, current);

            current = history[^1];
            history.RemoveAt(history.Count - 1);
            return current;
        }
    }

    public bool Remove(AudioTrack track)
    {
        lock (sync)
        {
            var index = upcoming.FindIndex(candidate => ReferenceEquals(candidate, track));
            if (index < 0)
                return false;

            upcoming.RemoveAt(index);
            return true;
        }
    }

    public void RemoveAt(int index)
    {
        lock (sync)
            upcoming.RemoveAt(index);
    }

    public void Move(int fromIndex, int toIndex)
    {
        lock (sync)
        {
            var track = upcoming[fromIndex];
            upcoming.RemoveAt(fromIndex);
            upcoming.Insert(toIndex, track);
        }
    }

    public bool Move(AudioTrack track, int offset)
    {
        lock (sync)
        {
            var fromIndex = upcoming.FindIndex(candidate => ReferenceEquals(candidate, track));
            if (fromIndex < 0)
                return false;

            var toIndex = fromIndex + offset;
            if (toIndex < 0 || toIndex >= upcoming.Count)
                return false;

            upcoming.RemoveAt(fromIndex);
            upcoming.Insert(toIndex, track);
            return true;
        }
    }

    public void Clear()
    {
        lock (sync)
            upcoming.Clear();
    }
}

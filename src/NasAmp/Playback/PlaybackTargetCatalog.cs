namespace NasAmp.Playback;

public sealed record PlaybackTargetInfo(
    string Id,
    string DisplayName,
    IPlaybackTarget Target);

public sealed class PlaybackTargetCatalog
{
    public const string LocalTargetId = "local";

    private readonly List<PlaybackTargetInfo> available;
    private readonly object sync = new();
    private PlaybackTargetInfo current;

    public PlaybackTargetCatalog(IEnumerable<PlaybackTargetInfo> targets)
    {
        available = targets.ToList();
        if (available.Count == 0)
            throw new ArgumentException("At least one playback target is required.", nameof(targets));

        if (available.Select(target => target.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != available.Count)
            throw new ArgumentException("Playback target IDs must be unique.", nameof(targets));

        current = available.FirstOrDefault(target =>
            string.Equals(target.Id, LocalTargetId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("A local playback target is required.", nameof(targets));
    }

    public IReadOnlyList<PlaybackTargetInfo> Available
    {
        get
        {
            lock (sync)
                return available.ToList().AsReadOnly();
        }
    }

    public PlaybackTargetInfo Current
    {
        get
        {
            lock (sync)
                return current;
        }
    }

    public IPlaybackTarget CurrentTarget => Current.Target;

    public bool Select(string id)
    {
        lock (sync)
        {
            var target = available.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return false;

            current = target;
            return true;
        }
    }

    public void Register(PlaybackTargetInfo target)
    {
        lock (sync)
        {
            if (available.Any(candidate =>
                    string.Equals(candidate.Id, target.Id, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"A playback target with ID '{target.Id}' is already registered.", nameof(target));

            available.Add(target);
        }
    }

    public bool RegisterOrUpdate(PlaybackTargetInfo target)
    {
        lock (sync)
        {
            var index = available.FindIndex(candidate =>
                string.Equals(candidate.Id, target.Id, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                available.Add(target);
                return true;
            }

            available[index] = target;
            if (string.Equals(current.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                current = target;
            return false;
        }
    }

    public bool Remove(string id)
    {
        lock (sync)
        {
            if (string.Equals(id, LocalTargetId, StringComparison.OrdinalIgnoreCase))
                return false;

            var target = available.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return false;

            if (ReferenceEquals(target, current))
            {
                target.Target.Stop();
                current = available.First(candidate =>
                    string.Equals(candidate.Id, LocalTargetId, StringComparison.OrdinalIgnoreCase));
            }

            available.Remove(target);
            return true;
        }
    }
}

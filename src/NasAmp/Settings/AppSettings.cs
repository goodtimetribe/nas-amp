namespace NasAmp.Settings;

public sealed class AppSettings
{
    public bool AutoResume { get; set; }
    public float Volume { get; set; } = 1f;
    public bool Muted { get; set; }
    public KeyboardShortcuts Shortcuts { get; set; } = new();
    public SavedTrack? LastTrack { get; set; }
    public double LastPositionSeconds { get; set; }
}

public sealed class KeyboardShortcuts
{
    public ConsoleKey PauseResume { get; set; } = ConsoleKey.Spacebar;
    public ConsoleKey SeekBackward { get; set; } = ConsoleKey.LeftArrow;
    public ConsoleKey SeekForward { get; set; } = ConsoleKey.RightArrow;
    public ConsoleKey VolumeUp { get; set; } = ConsoleKey.UpArrow;
    public ConsoleKey VolumeDown { get; set; } = ConsoleKey.DownArrow;
    public ConsoleKey Mute { get; set; } = ConsoleKey.M;
    public ConsoleKey Next { get; set; } = ConsoleKey.N;
    public ConsoleKey Previous { get; set; } = ConsoleKey.P;
    public ConsoleKey Stop { get; set; } = ConsoleKey.Q;
}

public sealed record SavedTrack(
    string Title,
    Uri ResourceUrl,
    string? Artist,
    string? Album);

using System.Text.Json;
using System.Text.Json.Serialization;

namespace NasAmp.Settings;

public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string filePath;

    public AppSettingsStore(string? filePath = null)
    {
        this.filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NasAmp",
            "settings.json");
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            return new AppSettings();

        await using var stream = File.OpenRead(filePath);
        var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, cancellationToken)
            ?? new AppSettings();
        settings.Shortcuts ??= new KeyboardShortcuts();
        if (settings.Shortcuts.Stop == ConsoleKey.Q)
            settings.Shortcuts.Stop = ConsoleKey.X;
        if (settings.Shortcuts.VolumeUp == ConsoleKey.UpArrow)
            settings.Shortcuts.VolumeUp = ConsoleKey.OemPlus;
        if (settings.Shortcuts.VolumeDown == ConsoleKey.DownArrow)
            settings.Shortcuts.VolumeDown = ConsoleKey.OemMinus;
        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException("The settings path has no parent directory.");
        Directory.CreateDirectory(directory);

        await using var stream = File.Create(filePath);
        await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken);
    }
}

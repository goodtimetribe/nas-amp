using System.Text.Json;

namespace NasAmp.Discovery;

public sealed class SelectedServerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string filePath;

    public SelectedServerStore(string? filePath = null)
    {
        this.filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NasAmp",
            "selected-server.json");
    }

    public async Task<MediaServer?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            return null;

        await using var stream = File.OpenRead(filePath);
        var saved = await JsonSerializer.DeserializeAsync<SavedServer>(stream, JsonOptions, cancellationToken);
        return saved?.ToMediaServer();
    }

    public async Task SaveAsync(MediaServer server, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException("The selected-server settings path has no parent directory.");
        Directory.CreateDirectory(directory);

        await using var stream = File.Create(filePath);
        await JsonSerializer.SerializeAsync(stream, SavedServer.FromMediaServer(server), JsonOptions, cancellationToken);
    }

    private sealed record SavedServer(string Name, Uri DescriptionUrl, Uri ControlUrl, string ServiceType)
    {
        public static SavedServer FromMediaServer(MediaServer server) =>
            new(server.Name, server.DescriptionUrl, server.ControlUrl, server.ServiceType);

        public MediaServer ToMediaServer() =>
            new(Name, DescriptionUrl, ControlUrl, ServiceType);
    }
}

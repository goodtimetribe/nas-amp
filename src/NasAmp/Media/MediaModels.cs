namespace NasAmp.Media;

public abstract record MediaEntry(string Id, string Title);

public sealed record MediaContainer(string Id, string Title) : MediaEntry(Id, Title);

public sealed record AudioTrack(
    string Id,
    string Title,
    Uri ResourceUrl,
    string? Artist = null,
    string? Album = null,
    Uri? AlbumArtUrl = null) : MediaEntry(Id, Title);

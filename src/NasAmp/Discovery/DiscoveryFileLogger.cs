namespace NasAmp.Discovery;

public sealed class DiscoveryFileLogger : IDisposable
{
    public DiscoveryFileLogger(string filePath)
    {
        FilePath = filePath;
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        writer = new StreamWriter(
            new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read),
            new System.Text.UTF8Encoding(false))
        {
            AutoFlush = true
        };
        writer.WriteLine();
        writer.WriteLine($"--- Discovery log started {DateTimeOffset.Now:O} ---");
    }

    public string FilePath { get; }

    public void Write(string message)
    {
        lock (writer)
        {
            writer.WriteLine($"{DateTimeOffset.Now:O} {message}");
        }
    }

    public void Dispose()
    {
        lock (writer)
        {
            writer.WriteLine($"--- Discovery log ended {DateTimeOffset.Now:O} ---");
            writer.Dispose();
        }
    }

    private readonly StreamWriter writer;
}

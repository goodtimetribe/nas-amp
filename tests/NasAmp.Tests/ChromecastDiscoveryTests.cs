using System.Net;
using NasAmp.Cast;
using NasAmp.Discovery;
using NasAmp.Media;
using NasAmp.Playback;
using Xunit;

namespace NasAmp.Tests;

public sealed class ChromecastDiscoveryTests
{
    [Fact]
    public void ServiceDiscoveryAddsFriendlyNamedCastTarget()
    {
        var local = new RecordingTarget();
        var transport = new FakeTransport();
        var logs = new List<string>();
        var catalog = CreateCatalog(local);
        using var discovery = new ChromecastDiscovery(transport, catalog, logs.Add);
        discovery.Start();

        transport.RaiseFound(Service("Den TV", "sony-den-tv", "Sony XBR-65X850E"));

        var target = Assert.Single(catalog.Available, item => item.Id == "cast:sony-den-tv");
        Assert.Equal("Den TV", target.DisplayName);
        var castTarget = Assert.IsType<ChromecastPlaybackTarget>(target.Target);
        Assert.Equal(8009, castTarget.Port);
        Assert.Equal("sony-den-tv", castTarget.DeviceId);
        Assert.Same(local, catalog.CurrentTarget);
        Assert.Contains(logs, log => log.Contains("model=Sony XBR-65X850E", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateAnnouncementsDoNotCreateDuplicateTargets()
    {
        var transport = new FakeTransport();
        var catalog = CreateCatalog(new RecordingTarget());
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();
        var service = Service("Den TV", "sony-den-tv", "Sony XBR-65X850E");

        transport.RaiseFound(service);
        transport.RaiseFound(service);

        Assert.Single(catalog.Available, item => item.Id == "cast:sony-den-tv");
    }

    [Fact]
    public void AddressAndPortChangesUpdateTheExistingTarget()
    {
        var transport = new FakeTransport();
        var catalog = CreateCatalog(new RecordingTarget());
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();

        transport.RaiseFound(Service("Den TV", "sony-den-tv", "Sony XBR-65X850E", "192.168.4.35", 8009));
        var firstTarget = catalog.Available.Single(item => item.Id == "cast:sony-den-tv").Target;
        transport.RaiseFound(Service("Den TV Updated", "sony-den-tv", "Sony XBR-65X850E", "192.168.4.36", 8010));

        var target = Assert.Single(catalog.Available, item => item.Id == "cast:sony-den-tv");
        Assert.Equal("Den TV Updated", target.DisplayName);
        var updated = Assert.IsType<ChromecastPlaybackTarget>(target.Target);
        Assert.NotSame(firstTarget, updated);
        Assert.Equal(8010, updated.Port);
        Assert.Equal("192.168.4.36", updated.Addresses.Single().ToString());
        Assert.Equal("sony-den-tv", updated.DeviceId);
        Assert.Equal("den-tv.local", updated.Endpoint.MdnsHost);
    }

    [Fact]
    public void MissingOptionalTxtFieldsUseInstanceNameWithoutBreakingDiscovery()
    {
        var transport = new FakeTransport();
        var catalog = CreateCatalog(new RecordingTarget());
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();

        transport.RaiseFound(new ChromecastServiceAdvertisement(
            "Den TV",
            "den-tv.local",
            [IPAddress.Parse("192.168.4.35")],
            8009,
            new Dictionary<string, string> { ["id"] = "" }));

        var target = Assert.Single(catalog.Available, item => item.Id == "cast:den tv");
        Assert.Equal("Den TV", target.DisplayName);
    }

    [Fact]
    public void TwoStableCastIdsProduceTwoTargets()
    {
        var transport = new FakeTransport();
        var catalog = CreateCatalog(new RecordingTarget());
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();

        transport.RaiseFound(Service("Den TV", "sony-den-tv", "Sony XBR-65X850E"));
        transport.RaiseFound(Service("Kitchen Speaker", "speaker-1", "Speaker"));

        Assert.Equal(3, catalog.Available.Count);
    }

    [Fact]
    public void CastGroupPortIsPreserved()
    {
        var transport = new FakeTransport();
        var catalog = CreateCatalog(new RecordingTarget());
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();

        transport.RaiseFound(Service("Home Speakers", "group-1", "Google Cast Group", port: 32231));

        var target = Assert.IsType<ChromecastPlaybackTarget>(
            catalog.Available.Single(item => item.Id == "cast:group-1").Target);
        Assert.Equal(32231, target.Endpoint.Port);
    }

    [Fact]
    public void DisappearanceFallsBackToLocalAndPreservesQueue()
    {
        var local = new RecordingTarget();
        var transport = new FakeTransport();
        var catalog = CreateCatalog(local);
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();
        var current = Track("current");
        var upcoming = Track("upcoming");
        var queue = new PlaybackQueue();
        queue.SetCurrent(current, [upcoming]);
        var service = Service("Den TV", "sony-den-tv", "Sony XBR-65X850E");

        transport.RaiseFound(service);
        Assert.True(catalog.Select("cast:sony-den-tv"));
        transport.RaiseLost(service);

        Assert.Same(local, catalog.CurrentTarget);
        Assert.Equal(current, queue.Current);
        Assert.Equal([upcoming], queue.Upcoming);
        Assert.DoesNotContain(catalog.Available, item => item.Id == "cast:sony-den-tv");
    }

    [Fact]
    public void DiscoveryDoesNotSelectNewCastTarget()
    {
        var transport = new FakeTransport();
        var catalog = CreateCatalog(new RecordingTarget());
        using var discovery = new ChromecastDiscovery(transport, catalog);
        discovery.Start();

        transport.RaiseFound(Service("Den TV", "sony-den-tv", "Sony XBR-65X850E"));

        Assert.Equal(PlaybackTargetCatalog.LocalTargetId, catalog.Current.Id);
    }

    [Fact]
    public void UnsupportedCastFormatIsRejectedBeforeConnection()
    {
        var target = new ChromecastPlaybackTarget(
            "device-1",
            "Den speaker",
            "Google Nest Mini",
            "speaker.local",
            [IPAddress.Parse("192.168.4.20")],
            8009,
            new FakeCastFactory());

        Assert.Throws<NotSupportedException>(() =>
            ChromecastPlaybackTarget.GetContentType(new Uri("https://example.test/test.ogg")));
    }

    private static PlaybackTargetCatalog CreateCatalog(RecordingTarget local) =>
        new([
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local)
        ]);

    private static ChromecastServiceAdvertisement Service(
        string friendlyName,
        string id,
        string model,
        string address = "192.168.4.35",
        int port = 8009) =>
        new(
            friendlyName,
            "den-tv.local",
            [IPAddress.Parse(address)],
            port,
            new Dictionary<string, string>
            {
                ["fn"] = friendlyName,
                ["id"] = id,
                ["md"] = model
            });

    private static AudioTrack Track(string title) =>
        new(title, title, new Uri($"https://example.test/{title}.mp3"));

    private sealed class FakeTransport : IChromecastDiscoveryTransport
    {
        public event Action<ChromecastServiceAdvertisement>? ServiceFound;
        public event Action<ChromecastServiceAdvertisement>? ServiceLost;

        public void Start()
        {
        }

        public void RaiseFound(ChromecastServiceAdvertisement service) =>
            ServiceFound?.Invoke(service);

        public void RaiseLost(ChromecastServiceAdvertisement service) =>
            ServiceLost?.Invoke(service);

        public void Dispose()
        {
        }
    }

    private sealed class RecordingTarget : IPlaybackTarget
    {
        public Task Completion => Task.CompletedTask;
        public AudioPlaybackState State => AudioPlaybackState.Stopped;
        public TimeSpan CurrentTime => TimeSpan.Zero;
        public TimeSpan? TotalTime => null;
        public float Volume { get; set; } = 1f;

        public Task PlayAsync(AudioTrack track) => Task.CompletedTask;
        public void Pause() { }
        public void Resume() { }
        public void Seek(TimeSpan position) { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakeCastFactory : ICastTransportFactory
    {
        public Task<ICastTransport> ConnectAsync(
            CastEndpoint endpoint,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The fake Cast transport should not be reached.");
    }
}

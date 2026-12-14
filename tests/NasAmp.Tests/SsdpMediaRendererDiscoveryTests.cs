using NasAmp.Discovery;
using NasAmp.Media;
using NasAmp.Playback;
using Xunit;

namespace NasAmp.Tests;

public sealed class SsdpMediaRendererDiscoveryTests
{
    [Fact]
    public async Task DiscoveredRendererIsAddedToCatalog()
    {
        var local = new RecordingTarget();
        var location = new Uri("http://renderer.test/device.xml");
        var transport = new FakeTransport(
            [new SsdpAdvertisement(location, "uuid:renderer-1::upnp:rootdevice", TimeSpan.FromMinutes(30))],
            [(location, RendererXml("uuid:renderer-1", "Living Room TV"))]);
        var catalog = CreateCatalog(local);

        await new SsdpMediaRendererDiscovery(transport, catalog).RefreshAsync();

        var renderer = Assert.Single(catalog.Available, target => target.Id == "uuid:renderer-1");
        Assert.Equal("Living Room TV", renderer.DisplayName);
        Assert.Same(local, catalog.CurrentTarget);
    }

    [Fact]
    public async Task DuplicateAnnouncementsDoNotCreateDuplicateTargets()
    {
        var local = new RecordingTarget();
        var location = new Uri("http://renderer.test/device.xml");
        var transport = new FakeTransport(
        [
            new SsdpAdvertisement(location, "uuid:renderer-1::upnp:rootdevice", null),
            new SsdpAdvertisement(location, "uuid:renderer-1::urn:schemas-upnp-org:device:MediaRenderer:1", null)
        ],
        [(location, RendererXml("uuid:renderer-1", "Living Room TV"))]);
        var catalog = CreateCatalog(local);

        await new SsdpMediaRendererDiscovery(transport, catalog).RefreshAsync();

        Assert.Single(catalog.Available, target => target.Id == "uuid:renderer-1");
        Assert.Equal(1, transport.GetDescriptionCount(location));
    }

    [Fact]
    public async Task MultipleIdentitiesForOneLocationArePreservedInDiagnostics()
    {
        var local = new RecordingTarget();
        var location = new Uri("http://renderer.test/device.xml");
        var transport = new FakeTransport(
        [
            new SsdpAdvertisement(location, "uuid:renderer-1::upnp:rootdevice", null, "upnp:rootdevice", "Device/1"),
            new SsdpAdvertisement(location, "uuid:renderer-1::urn:schemas-upnp-org:device:MediaRenderer:2", null, "urn:schemas-upnp-org:device:MediaRenderer:2", "Device/1")
        ],
        [(location, RendererXml("uuid:renderer-1", "Living Room TV"))]);
        var logs = new List<string>();
        var catalog = CreateCatalog(local);

        await new SsdpMediaRendererDiscovery(transport, catalog, logs.Add).RefreshAsync();

        var identityLog = Assert.Single(logs, log => log.StartsWith("SSDP LOCATION identity:", StringComparison.Ordinal));
        Assert.Contains("ST=upnp:rootdevice", identityLog);
        Assert.Contains("ST=urn:schemas-upnp-org:device:MediaRenderer:2", identityLog);
        Assert.Contains("USN=uuid:renderer-1::upnp:rootdevice", identityLog);
        Assert.Contains("USN=uuid:renderer-1::urn:schemas-upnp-org:device:MediaRenderer:2", identityLog);
    }

    [Fact]
    public async Task MissingRendererIsRemovedOnRefresh()
    {
        var local = new RecordingTarget();
        var location = new Uri("http://renderer.test/device.xml");
        var transport = new FakeTransport(
            [new SsdpAdvertisement(location, "uuid:renderer-1", null)],
            [(location, RendererXml("uuid:renderer-1", "Living Room TV"))]);
        var catalog = CreateCatalog(local);
        var discovery = new SsdpMediaRendererDiscovery(transport, catalog);

        await discovery.RefreshAsync();
        transport.Advertisements = [];
        await discovery.RefreshAsync();

        Assert.DoesNotContain(catalog.Available, target => target.Id == "uuid:renderer-1");
        Assert.Same(local, catalog.CurrentTarget);
    }

    [Fact]
    public async Task SelectedRendererDisappearanceFallsBackWithoutChangingQueue()
    {
        var local = new RecordingTarget();
        var location = new Uri("http://renderer.test/device.xml");
        var transport = new FakeTransport(
            [new SsdpAdvertisement(location, "uuid:renderer-1", null)],
            [(location, RendererXml("uuid:renderer-1", "Living Room TV"))]);
        var catalog = CreateCatalog(local);
        var discovery = new SsdpMediaRendererDiscovery(transport, catalog);
        var first = Track("first");
        var second = Track("second");
        var queue = new PlaybackQueue();
        queue.SetCurrent(first, [second]);

        await discovery.RefreshAsync();
        Assert.True(catalog.Select("uuid:renderer-1"));
        transport.Advertisements = [];
        await discovery.RefreshAsync();

        Assert.Same(local, catalog.CurrentTarget);
        Assert.Equal(first, queue.Current);
        Assert.Equal([second], queue.Upcoming);
    }

    [Fact]
    public async Task DiscoveryDoesNotChangeCurrentTargetWhenAddingRenderer()
    {
        var local = new RecordingTarget();
        var location = new Uri("http://renderer.test/device.xml");
        var transport = new FakeTransport(
            [new SsdpAdvertisement(location, "uuid:renderer-1", null)],
            [(location, RendererXml("uuid:renderer-1", "Living Room TV"))]);
        var catalog = CreateCatalog(local);

        await new SsdpMediaRendererDiscovery(transport, catalog).RefreshAsync();

        Assert.Same(local, catalog.CurrentTarget);
    }

    [Fact]
    public async Task MalformedOrUnreachableDescriptionsDoNotBreakLocalPlayback()
    {
        var local = new RecordingTarget();
        var malformedLocation = new Uri("http://malformed.test/device.xml");
        var unreachableLocation = new Uri("http://unreachable.test/device.xml");
        var transport = new FakeTransport(
        [
            new SsdpAdvertisement(malformedLocation, "uuid:malformed", null),
            new SsdpAdvertisement(unreachableLocation, "uuid:unreachable", null)
        ],
        [
            (malformedLocation, "<root><device>"),
            (unreachableLocation, new HttpRequestException())
        ]);
        var catalog = CreateCatalog(local);

        await new SsdpMediaRendererDiscovery(transport, catalog).RefreshAsync();

        Assert.Single(catalog.Available);
        Assert.Same(local, catalog.CurrentTarget);
    }

    [Fact]
    public void LocalTargetCannotBeRemoved()
    {
        var local = new RecordingTarget();
        var catalog = CreateCatalog(local);

        Assert.False(catalog.Remove(PlaybackTargetCatalog.LocalTargetId));
        Assert.Same(local, catalog.CurrentTarget);
        Assert.Single(catalog.Available);
    }

    [Fact]
    public void MixedCaseSsdpHeadersAndOptionalFieldsAreAccepted()
    {
        var response = string.Join("\r\n",
            "HTTP/1.1 200 OK",
            "lOcAtIoN: http://renderer.test:1400/device.xml",
            "uSn: uuid:renderer-1::upnp:rootdevice",
            "sT: upnp:rootdevice",
            "SeRvEr: Example/1.0 UPnP/1.1",
            "CaChE-CoNtRoL: public, max-age = 1800",
            "X-Extra: ignored",
            "",
            "");

        Assert.True(SsdpResponseParser.TryParse(
            System.Text.Encoding.ASCII.GetBytes(response),
            out var advertisement));
        Assert.Equal("http://renderer.test:1400/device.xml", advertisement.Location.AbsoluteUri);
        Assert.Equal("uuid:renderer-1::upnp:rootdevice", advertisement.UniqueServiceName);
        Assert.Equal("upnp:rootdevice", advertisement.SearchTarget);
        Assert.Equal("Example/1.0 UPnP/1.1", advertisement.Server);
    }

    [Fact]
    public void NestedDefaultNamespaceMediaRendererIsParsedWithoutOptionalFields()
    {
        var xml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:Basic:1</deviceType>
                <deviceList>
                  <device>
                    <deviceType>urn:schemas-upnp-org:device:MediaRenderer:2</deviceType>
                    <UDN>uuid:nested-renderer</UDN>
                  </device>
                </deviceList>
              </device>
            </root>
            """;

        var renderer = NasAmp.Upnp.DeviceDescription.ParseMediaRenderer(
            xml,
            new Uri("http://renderer.test/device.xml"));

        Assert.NotNull(renderer);
        Assert.Equal("uuid:nested-renderer", renderer.Id);
        Assert.Equal("renderer.test", renderer.FriendlyName);
    }

    [Fact]
    public void MediaRendererVersionsWhitespaceAndPrefixedNamespacesAreAccepted()
    {
        var xml = """
            <d:root xmlns:d="urn:schemas-upnp-org:device-1-0">
              <d:device>
                <d:deviceType> urn:schemas-upnp-org:device:MediaRenderer:7 </d:deviceType>
                <d:friendlyName>Bedroom Renderer</d:friendlyName>
                <d:UDN>uuid:renderer-7</d:UDN>
              </d:device>
            </d:root>
            """;

        var renderer = NasAmp.Upnp.DeviceDescription.ParseMediaRenderer(
            xml,
            new Uri("http://renderer.test/device.xml"));

        Assert.NotNull(renderer);
        Assert.Equal("uuid:renderer-7", renderer.Id);
    }

    [Fact]
    public void UnrelatedServicesDoNotMakeADeviceAMediaRenderer()
    {
        var xml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:MediaServer:1</deviceType>
                <friendlyName>NAS</friendlyName>
                <manufacturer>Example</manufacturer>
                <modelName>Storage</modelName>
                <UDN>uuid:nas</UDN>
                <serviceList>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
                  </service>
                </serviceList>
              </device>
            </root>
            """;

        Assert.Null(NasAmp.Upnp.DeviceDescription.ParseMediaRenderer(
            xml,
            new Uri("http://nas.test/device.xml")));
    }

    private static PlaybackTargetCatalog CreateCatalog(RecordingTarget local) =>
        new([
            new PlaybackTargetInfo(PlaybackTargetCatalog.LocalTargetId, "Local", local)
        ]);

    private static AudioTrack Track(string title) =>
        new(title, title, new Uri($"https://example.test/{title}.mp3"));

    private static string RendererXml(string id, string name) =>
        $"""
        <root xmlns="urn:schemas-upnp-org:device-1-0">
          <device>
            <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
            <friendlyName>{name}</friendlyName>
            <UDN>{id}</UDN>
          </device>
        </root>
        """;

    private sealed class FakeTransport(
        IReadOnlyList<SsdpAdvertisement> advertisements,
        IEnumerable<(Uri Location, object Result)> descriptions) : ISsdpDiscoveryTransport
    {
        private readonly Dictionary<Uri, object> descriptions = descriptions.ToDictionary(item => item.Location, item => item.Result);
        private readonly Dictionary<Uri, int> descriptionCounts = new();

        public IReadOnlyList<SsdpAdvertisement> Advertisements { get; set; } = advertisements;

        public int GetDescriptionCount(Uri location) =>
            descriptionCounts.GetValueOrDefault(location);

        public Task<IReadOnlyList<SsdpAdvertisement>> SearchAsync(
            string searchTarget,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Advertisements);

        public Task<string> GetDescriptionAsync(Uri location, CancellationToken cancellationToken = default)
        {
            descriptionCounts[location] = descriptionCounts.GetValueOrDefault(location) + 1;
            var result = descriptions[location];
            return result switch
            {
                string xml => Task.FromResult(xml),
                Exception exception => Task.FromException<string>(exception),
                _ => throw new InvalidOperationException()
            };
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
}

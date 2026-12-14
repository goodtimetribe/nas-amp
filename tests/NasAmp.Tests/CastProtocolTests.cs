using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using NasAmp.Cast;
using NasAmp.Cast.Protocol;
using NasAmp.Media;
using NasAmp.Playback;
using Xunit;

namespace NasAmp.Tests;

public sealed class CastProtocolTests
{
    [Fact]
    public void FramingUsesBigEndianLengthAndRoundTripsProtobuf()
    {
        var message = new CastMessage
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = "sender-0",
            DestinationId = "receiver-0",
            Namespace = "urn:x-cast:test",
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8("{\"type\":\"PING\"}")
        };

        var frame = CastFraming.Frame(message);

        Assert.Equal(frame.Length - 4, CastFraming.ReadLength(frame.AsSpan(0, 4)));
        var parsed = CastFraming.Parse(frame.AsSpan(4));
        Assert.Equal(message.Namespace, parsed.Namespace);
        Assert.Equal(message.PayloadUtf8.ToStringUtf8(), parsed.PayloadUtf8.ToStringUtf8());
    }

    [Fact]
    public async Task RequestsAreCorrelatedByRequestId()
    {
        var transport = new FakeTransport();
        await using var connection = new CastConnection(transport);
        await connection.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();
        var request = connection.RequestAsync(
            "urn:x-cast:test",
            new JsonObject { ["type"] = "GET_STATUS" });
        var sent = await transport.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var requestId = JsonNode.Parse(sent.PayloadUtf8.ToStringUtf8())!["requestId"]!.GetValue<int>();

        await transport.Receive.Writer.WriteAsync(new CastMessage
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = "receiver-0",
            DestinationId = "sender-0",
            Namespace = sent.Namespace,
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8(new JsonObject
            {
                ["type"] = "RESPONSE",
                ["requestId"] = requestId
            }.ToJsonString())
        });

        var response = await request;
        Assert.Equal("RESPONSE", response["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task IncomingPingGetsPongOnTheHeartbeatNamespace()
    {
        var transport = new FakeTransport();
        await using var connection = new CastConnection(transport);
        await connection.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();

        await transport.Receive.Writer.WriteAsync(Message(
            CastConnection.HeartbeatNamespace,
            """{"type":"PING"}""",
            "receiver-0",
            "sender-0"));

        var pong = await transport.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(CastConnection.HeartbeatNamespace, pong.Namespace);
        Assert.Contains("\"PONG\"", pong.PayloadUtf8.ToStringUtf8());
    }

    [Fact]
    public async Task ReceiverStatusParsesVolumeMuteAndApplications()
    {
        var transport = new FakeTransport();
        var factory = new FakeFactory(transport);
        await using var session = new CastReceiverSession(
            new CastEndpoint("192.168.4.35", 8010),
            factory);
        await session.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();

        var statusTask = session.GetStatusAsync();
        var request = await transport.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var requestId = JsonNode.Parse(request.PayloadUtf8.ToStringUtf8())!["requestId"]!.GetValue<int>();
        var statusPayload = new JsonObject
        {
            ["type"] = "RECEIVER_STATUS",
            ["requestId"] = requestId,
            ["status"] = new JsonObject
            {
                ["volume"] = new JsonObject { ["level"] = 0.4, ["muted"] = true },
                ["applications"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["appId"] = "CC1AD845",
                        ["sessionId"] = "session-1",
                        ["transportId"] = "transport-1",
                        ["displayName"] = "Default Media Receiver",
                        ["statusText"] = "Ready"
                    }
                }
            }
        };
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            statusPayload.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var status = await statusTask;
        var application = Assert.Single(status.Applications);
        Assert.Equal(1, factory.ConnectCount);
        Assert.Equal(0.4f, status.VolumeLevel);
        Assert.True(status.IsMuted);
        Assert.Equal("session-1", application.SessionId);
        Assert.Equal("transport-1", application.TransportId);
        Assert.Equal("Default Media Receiver", application.DisplayName);
    }

    [Fact]
    public async Task DefaultMediaReceiverIsLaunchedOnlyWhenNotAlreadyRunning()
    {
        var transport = new FakeTransport();
        var factory = new FakeFactory(transport);
        await using var session = new CastReceiverSession(
            new CastEndpoint("192.168.4.35", 8010),
            factory);
        await session.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();

        var ensureTask = session.EnsureDefaultMediaReceiverAsync();
        var statusRequest = await transport.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!.GetValue<int>();
        var emptyStatus = new JsonObject
        {
            ["type"] = "RECEIVER_STATUS",
            ["requestId"] = statusId,
            ["status"] = new JsonObject { ["applications"] = new JsonArray() }
        };
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            emptyStatus.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var launchRequest = await transport.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var launchId = JsonNode.Parse(launchRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!.GetValue<int>();
        Assert.Contains("CC1AD845", launchRequest.PayloadUtf8.ToStringUtf8());
        var launchResponse = new JsonObject
        {
            ["type"] = "LAUNCH",
            ["requestId"] = launchId,
            ["result"] = new JsonObject
            {
                ["appId"] = "CC1AD845",
                ["sessionId"] = "session-2",
                ["transportId"] = "transport-2"
            }
        };
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            launchResponse.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var applicationConnect = await transport.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("transport-2", applicationConnect.DestinationId);
        Assert.Equal("session-2", (await ensureTask).SessionId);
    }

    [Fact]
    public async Task DefaultMediaReceiverUsesAsynchronousStatusAfterIncompleteLaunchResponse()
    {
        var transport = new FakeTransport();
        var factory = new FakeFactory(transport);
        await using var session = new CastReceiverSession(
            new CastEndpoint("192.168.4.35", 8010),
            factory);
        await session.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();

        var ensureTask = session.EnsureDefaultMediaReceiverAsync();
        var statusRequest = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
            .GetValue<int>();
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = statusId,
                ["status"] = new JsonObject { ["applications"] = new JsonArray() }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var launchRequest = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var launchId = JsonNode.Parse(launchRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
            .GetValue<int>();
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "LAUNCH",
                ["requestId"] = launchId,
                ["result"] = new JsonObject { ["appId"] = "CC1AD845" }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));

        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["status"] = new JsonObject
                {
                    ["applications"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["appId"] = "CC1AD845",
                            ["sessionId"] = "session-async",
                            ["transportId"] = "transport-async"
                        }
                    }
                }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var applicationConnect = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var application = await ensureTask;
        Assert.Equal("session-async", application.SessionId);
        Assert.Equal("transport-async", application.TransportId);
        Assert.Equal("transport-async", applicationConnect.DestinationId);
    }

    [Fact]
    public async Task ChromecastConnectionDiagnosticReturnsSuccessMessage()
    {
        var transport = new FakeTransport();
        var target = new ChromecastPlaybackTarget(
            "office-speaker",
            "Office speaker",
            "Google Home Mini",
            "office-speaker.local.",
            [IPAddress.Parse("192.168.4.70")],
            8009,
            new FakeFactory(transport));

        var resultTask = target.TestConnectionAsync();
        await transport.Sent.Reader.ReadAsync();
        var request = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var requestId = JsonNode.Parse(request.PayloadUtf8.ToStringUtf8())!["requestId"]!
            .GetValue<int>();
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = requestId,
                ["status"] = new JsonObject
                {
                    ["volume"] = new JsonObject { ["level"] = 0.3, ["muted"] = false },
                    ["applications"] = new JsonArray()
                }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var result = await resultTask;
        Assert.True(result.Succeeded);
        Assert.Equal(
            "Connection successful: Office speaker. Volume: 30% Muted: No",
            result.Message);
        Assert.DoesNotContain("warning", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChromecastSessionDiagnosticReturnsSuccessWithoutMediaLoad()
    {
        var transport = new FakeTransport();
        var target = new ChromecastPlaybackTarget(
            "office-speaker",
            "Office speaker",
            "Google Home Mini",
            "office-speaker.local.",
            [IPAddress.Parse("192.168.4.70")],
            8009,
            new FakeFactory(transport));

        var resultTask = target.EnsureSessionAsync();
        await transport.Sent.Reader.ReadAsync();
        var request = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var requestId = JsonNode.Parse(request.PayloadUtf8.ToStringUtf8())!["requestId"]!
            .GetValue<int>();
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = requestId,
                ["status"] = new JsonObject
                {
                    ["applications"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["appId"] = "CC1AD845",
                            ["sessionId"] = "session-1",
                            ["transportId"] = "transport-1"
                        }
                    }
                }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var applicationConnect = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var result = await resultTask;
        Assert.True(result.Succeeded);
        Assert.Equal("Cast session ready: Office speaker", result.Message);
        Assert.Equal("transport-1", applicationConnect.DestinationId);
        Assert.DoesNotContain(
            transport.SentMessages,
            message => message.Namespace == "urn:x-cast:com.google.cast.media");
    }

    [Fact]
    public async Task MediaLoadUsesApplicationTransportAndParsesBufferingStatus()
    {
        var transport = new FakeTransport();
        await using var session = new CastReceiverSession(
            new CastEndpoint("192.168.4.70", 8009),
            new FakeFactory(transport));
        await session.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();

        var ensureTask = session.EnsureDefaultMediaReceiverAsync();
        var statusRequest = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
            .GetValue<int>();
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = statusId,
                ["status"] = new JsonObject
                {
                    ["applications"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["appId"] = "CC1AD845",
                            ["sessionId"] = "session-1",
                            ["transportId"] = "transport-1"
                        }
                    }
                }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));
        await ensureTask;
        var applicationConnect = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("transport-1", applicationConnect.DestinationId);

        var loadTask = session.LoadAsync(
            new Uri("http://192.168.5.50:4567/media/opaque-id"),
            "audio/mpeg",
            "Track",
            "Artist",
            "Album");
        var load = await transport.Sent.Reader.ReadAsync()
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(CastProtocolConstants.MediaNamespace, load.Namespace);
        Assert.Equal("transport-1", load.DestinationId);
        var loadPayload = JsonNode.Parse(load.PayloadUtf8.ToStringUtf8())!;
        Assert.Equal("LOAD", loadPayload["type"]!.GetValue<string>());
        Assert.Equal(
            "http://192.168.5.50:4567/media/opaque-id",
            loadPayload["media"]!["contentId"]!.GetValue<string>());
        Assert.Equal("audio/mpeg", loadPayload["media"]!["contentType"]!.GetValue<string>());
        Assert.Equal("BUFFERED", loadPayload["media"]!["streamType"]!.GetValue<string>());
        Assert.True(loadPayload["autoplay"]!.GetValue<bool>());
        Assert.Equal(0, loadPayload["currentTime"]!.GetValue<int>());

        var loadId = loadPayload["requestId"]!.GetValue<int>();
        await transport.Receive.Writer.WriteAsync(Message(
            CastProtocolConstants.MediaNamespace,
            new JsonObject
            {
                ["type"] = "MEDIA_STATUS",
                ["requestId"] = loadId,
                ["status"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["mediaSessionId"] = 7,
                        ["playerState"] = "BUFFERING",
                        ["currentTime"] = 0.0,
                        ["media"] = new JsonObject
                        {
                            ["contentId"] = "http://192.168.5.50:4567/media/opaque-id"
                        }
                    }
                }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));

        var mediaStatus = await loadTask;
        Assert.Equal(7, mediaStatus.MediaSessionId);
        Assert.Equal("BUFFERING", mediaStatus.PlayerState);
        Assert.Equal("audio/mpeg", loadPayload["media"]!["contentType"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChromecastPlayAsyncRegistersMediaAndStartsRemotePlayback()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
        await File.WriteAllTextAsync(path, "audio");
        try
        {
            var transport = new FakeTransport();
            await using var mediaServer = new LocalMediaServer(new HttpClient());
            using var target = new ChromecastPlaybackTarget(
                "office-speaker",
                "Office speaker",
                "Google Home Mini",
                "office-speaker.local.",
                [IPAddress.Parse("192.168.4.70")],
                8009,
                new FakeFactory(transport),
                mediaServer: mediaServer,
                addressSelector: new FixedAddressSelector(IPAddress.Loopback));

            var playTask = target.PlayAsync(new AudioTrack(
                "track",
                "Track",
                new Uri(path),
                "Artist",
                "Album"));
            await transport.Sent.Reader.ReadAsync();
            var statusRequest = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
                .GetValue<int>();
            await transport.Receive.Writer.WriteAsync(Message(
                CastReceiverSession.ReceiverNamespace,
                new JsonObject
                {
                    ["type"] = "RECEIVER_STATUS",
                    ["requestId"] = statusId,
                    ["status"] = new JsonObject
                    {
                        ["applications"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["appId"] = "CC1AD845",
                                ["sessionId"] = "session-1",
                                ["transportId"] = "transport-1"
                            }
                        }

                    }
                }.ToJsonString(),
                "receiver-0",
                "sender-0"));
            await transport.Sent.Reader.ReadAsync();

            var load = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var loadPayload = JsonNode.Parse(load.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal("transport-1", load.DestinationId);
            Assert.StartsWith(
                "http://127.0.0.1:",
                loadPayload["media"]!["contentId"]!.GetValue<string>());
            Assert.Equal("audio/mpeg", loadPayload["media"]!["contentType"]!.GetValue<string>());

            var loadId = loadPayload["requestId"]!.GetValue<int>();
            await transport.Receive.Writer.WriteAsync(Message(
                CastProtocolConstants.MediaNamespace,
                new JsonObject
                {
                    ["type"] = "MEDIA_STATUS",
                    ["requestId"] = loadId,
                    ["status"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["mediaSessionId"] = 1,
                            ["playerState"] = "BUFFERING",
                            ["currentTime"] = 0
                        }
                    }
                }.ToJsonString(),
                "receiver-0",
                "sender-0"));

            await playTask;
            Assert.Equal(AudioPlaybackState.Playing, target.State);
            target.Stop();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ChromecastTransportControlsUseTheActiveMediaSession()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
        await File.WriteAllTextAsync(path, "audio");
        try
        {
            var transport = new FakeTransport();
            await using var mediaServer = new LocalMediaServer(new HttpClient());
            using var target = new ChromecastPlaybackTarget(
                "office-speaker",
                "Office speaker",
                "Google Home Mini",
                "office-speaker.local.",
                [IPAddress.Parse("192.168.4.70")],
                8009,
                new FakeFactory(transport),
                mediaServer: mediaServer,
                addressSelector: new FixedAddressSelector(IPAddress.Loopback));

            var playTask = target.PlayAsync(new AudioTrack(
                "track", "Track", new Uri(path)));
            await transport.Sent.Reader.ReadAsync();
            var statusRequest = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
                .GetValue<int>();
            await SendReceiverStatusAsync(transport, statusId, "transport-1");
            await transport.Sent.Reader.ReadAsync();
            var load = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var loadPayload = JsonNode.Parse(load.PayloadUtf8.ToStringUtf8())!;
            var loadId = loadPayload["requestId"]!.GetValue<int>();
            await SendMediaStatusAsync(transport, loadId, 7, "BUFFERING", 0);
            await playTask;

            var pauseTask = target.PauseAsync();
            var pause = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var pausePayload = JsonNode.Parse(pause.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal(CastProtocolConstants.MediaNamespace, pause.Namespace);
            Assert.Equal("transport-1", pause.DestinationId);
            Assert.Equal("PAUSE", pausePayload["type"]!.GetValue<string>());
            Assert.Equal(7, pausePayload["mediaSessionId"]!.GetValue<int>());
            await SendMediaStatusAsync(
                transport,
                pausePayload["requestId"]!.GetValue<int>(),
                7,
                "PAUSED",
                12);
            await pauseTask;
            Assert.Equal(AudioPlaybackState.Paused, target.State);

            var resumeTask = target.ResumeAsync();
            var resume = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var resumePayload = JsonNode.Parse(resume.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal("PLAY", resumePayload["type"]!.GetValue<string>());
            Assert.Equal(7, resumePayload["mediaSessionId"]!.GetValue<int>());
            await SendMediaStatusAsync(
                transport,
                resumePayload["requestId"]!.GetValue<int>(),
                7,
                "PLAYING",
                12);
            await resumeTask;
            Assert.Equal(AudioPlaybackState.Playing, target.State);

            var seekTask = target.SeekAsync(TimeSpan.FromSeconds(60));
            var seek = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var seekPayload = JsonNode.Parse(seek.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal("SEEK", seekPayload["type"]!.GetValue<string>());
            Assert.Equal(60, seekPayload["currentTime"]!.GetValue<double>());
            Assert.Equal("PLAYBACK", seekPayload["resumeState"]!.GetValue<string>());
            await SendMediaStatusAsync(
                transport,
                seekPayload["requestId"]!.GetValue<int>(),
                7,
                "PLAYING",
                60);
            await seekTask;
            Assert.Equal(TimeSpan.FromSeconds(60), target.CurrentTime);

            var stopTask = target.StopAsync();
            var stop = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var stopPayload = JsonNode.Parse(stop.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal("STOP", stopPayload["type"]!.GetValue<string>());
            Assert.Equal(7, stopPayload["mediaSessionId"]!.GetValue<int>());
            await SendMediaStatusAsync(
                transport,
                stopPayload["requestId"]!.GetValue<int>(),
                7,
                "IDLE",
                60,
                "FINISHED");
            await stopTask;
            Assert.Equal(AudioPlaybackState.Stopped, target.State);
            Assert.Equal(
                1,
                transport.SentMessages.Count(message =>
                    message.Namespace == CastProtocolConstants.MediaNamespace
                    && JsonNode.Parse(message.PayloadUtf8.ToStringUtf8())!["type"]!
                        .GetValue<string>() == "LOAD"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ChromecastReceiverVolumeAndMuteUseReceiverStateWithoutReloadingMedia()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
        await File.WriteAllTextAsync(path, "audio");
        try
        {
            var transport = new FakeTransport();
            await using var mediaServer = new LocalMediaServer(new HttpClient());
            using var target = new ChromecastPlaybackTarget(
                "office-speaker",
                "Office speaker",
                "Google Home Mini",
                "office-speaker.local.",
                [IPAddress.Parse("192.168.4.70")],
                8009,
                new FakeFactory(transport),
                mediaServer: mediaServer,
                addressSelector: new FixedAddressSelector(IPAddress.Loopback));

            var playTask = target.PlayAsync(new AudioTrack(
                "track", "Track", new Uri(path)));
            await transport.Sent.Reader.ReadAsync();
            var statusRequest = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
                .GetValue<int>();
            await SendReceiverStatusAsync(transport, statusId, "transport-1");
            await transport.Sent.Reader.ReadAsync();
            var load = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var loadId = JsonNode.Parse(load.PayloadUtf8.ToStringUtf8())!["requestId"]!
                .GetValue<int>();
            await SendMediaStatusAsync(transport, loadId, 7, "PLAYING", 23);
            await playTask;

            var clampTask = target.SetVolumeAsync(2f);
            var clamped = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var clampedPayload = JsonNode.Parse(clamped.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal(1f, clampedPayload["volume"]!["level"]!.GetValue<float>());
            await SendReceiverVolumeStatusAsync(
                transport,
                clampedPayload["requestId"]!.GetValue<int>(),
                1f,
                false);
            await clampTask;

            var volumeTask = target.SetVolumeAsync(0.5f);
            var volume = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var volumePayload = JsonNode.Parse(volume.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal(CastProtocolConstants.ReceiverNamespace, volume.Namespace);
            Assert.Equal(CastConnection.ReceiverId, volume.DestinationId);
            Assert.Equal("SET_VOLUME", volumePayload["type"]!.GetValue<string>());
            Assert.Equal(0.5f, volumePayload["volume"]!["level"]!.GetValue<float>());
            Assert.Null(volumePayload["volume"]!["muted"]);
            Assert.Null(volumePayload["mediaSessionId"]);
            await SendReceiverVolumeStatusAsync(
                transport,
                volumePayload["requestId"]!.GetValue<int>(),
                0.5f,
                false);
            await volumeTask;
            Assert.Equal(0.5f, target.ReceiverVolume);
            Assert.False(target.ReceiverMuted);
            Assert.Equal(AudioPlaybackState.Playing, target.State);

            var muteTask = target.SetMutedAsync(true);
            var mute = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var mutePayload = JsonNode.Parse(mute.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal(CastProtocolConstants.ReceiverNamespace, mute.Namespace);
            Assert.Equal(CastConnection.ReceiverId, mute.DestinationId);
            Assert.Equal("SET_VOLUME", mutePayload["type"]!.GetValue<string>());
            Assert.True(mutePayload["volume"]!["muted"]!.GetValue<bool>());
            Assert.Null(mutePayload["volume"]!["level"]);
            await SendReceiverVolumeStatusAsync(
                transport,
                mutePayload["requestId"]!.GetValue<int>(),
                0.5f,
                true);
            await muteTask;
            Assert.True(target.ReceiverMuted);
            Assert.Equal(0.5f, target.ReceiverVolume);
            Assert.Equal(AudioPlaybackState.Playing, target.State);

            var unmuteTask = target.SetMutedAsync(false);
            var unmute = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var unmutePayload = JsonNode.Parse(unmute.PayloadUtf8.ToStringUtf8())!;
            Assert.False(unmutePayload["volume"]!["muted"]!.GetValue<bool>());
            Assert.Null(unmutePayload["volume"]!["level"]);
            await SendReceiverVolumeStatusAsync(
                transport,
                unmutePayload["requestId"]!.GetValue<int>(),
                0.5f,
                false);
            await unmuteTask;
            Assert.False(target.ReceiverMuted);
            Assert.Equal(0.5f, target.ReceiverVolume);
            Assert.Equal(
                1,
                transport.SentMessages.Count(message =>
                    message.Namespace == CastProtocolConstants.MediaNamespace
                    && JsonNode.Parse(message.PayloadUtf8.ToStringUtf8())!["type"]!
                        .GetValue<string>() == "LOAD"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ChromecastNaturalCompletionKeepsSessionForTheNextLoad()
    {
        var firstPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
        var secondPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp3");
        await File.WriteAllTextAsync(firstPath, "first");
        await File.WriteAllTextAsync(secondPath, "second");
        try
        {
            var transport = new FakeTransport();
            var factory = new FakeFactory(transport);
            await using var mediaServer = new LocalMediaServer(new HttpClient());
            using var target = new ChromecastPlaybackTarget(
                "office-speaker",
                "Office speaker",
                "Google Home Mini",
                "office-speaker.local.",
                [IPAddress.Parse("192.168.4.70")],
                8009,
                factory,
                mediaServer: mediaServer,
                addressSelector: new FixedAddressSelector(IPAddress.Loopback));

            var firstPlay = target.PlayAsync(new AudioTrack(
                "first", "First", new Uri(firstPath)));
            await transport.Sent.Reader.ReadAsync();
            var statusRequest = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var statusId = JsonNode.Parse(statusRequest.PayloadUtf8.ToStringUtf8())!["requestId"]!
                .GetValue<int>();
            await SendReceiverStatusAsync(transport, statusId, "transport-1");
            await transport.Sent.Reader.ReadAsync();
            var firstLoad = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var firstLoadId = JsonNode.Parse(firstLoad.PayloadUtf8.ToStringUtf8())!["requestId"]!
                .GetValue<int>();
            await SendMediaStatusAsync(transport, firstLoadId, 7, "PLAYING", 0);
            await firstPlay;

            await SendMediaStatusAsync(transport, 0, 7, "IDLE", 120, "FINISHED");
            await target.Completion;
            Assert.Equal(AudioPlaybackState.Stopped, target.State);

            var secondPlay = target.PlayAsync(new AudioTrack(
                "second", "Second", new Uri(secondPath)));
            var secondLoad = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(CastProtocolConstants.MediaNamespace, secondLoad.Namespace);
            Assert.Equal("transport-1", secondLoad.DestinationId);
            var secondLoadPayload = JsonNode.Parse(secondLoad.PayloadUtf8.ToStringUtf8())!;
            Assert.Equal("LOAD", secondLoadPayload["type"]!.GetValue<string>());
            var secondLoadId = secondLoadPayload["requestId"]!.GetValue<int>();
            await SendMediaStatusAsync(transport, secondLoadId, 8, "BUFFERING", 0);
            await secondPlay;

            Assert.Equal(1, factory.ConnectCount);
            Assert.Equal(
                2,
                transport.SentMessages.Count(message =>
                    message.Namespace == CastProtocolConstants.MediaNamespace
                    && JsonNode.Parse(message.PayloadUtf8.ToStringUtf8())!["type"]!
                        .GetValue<string>() == "LOAD"));
            Assert.Equal(AudioPlaybackState.Playing, target.State);

            await SendMediaStatusAsync(transport, 0, 7, "IDLE", 120, "FINISHED");
            Assert.Equal(AudioPlaybackState.Playing, target.State);
            Assert.False(target.Completion.IsCompleted);

            var stopTask = target.StopAsync();
            var stop = await transport.Sent.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            var stopPayload = JsonNode.Parse(stop.PayloadUtf8.ToStringUtf8())!;
            await SendMediaStatusAsync(
                transport,
                stopPayload["requestId"]!.GetValue<int>(),
                8,
                "IDLE",
                0,
                "CANCELLED");
            await stopTask;
        }
        finally
        {
            File.Delete(firstPath);
            File.Delete(secondPath);
        }
    }

    private static async Task SendReceiverStatusAsync(
        FakeTransport transport,
        int requestId,
        string transportId)
    {
        await transport.Receive.Writer.WriteAsync(Message(
            CastReceiverSession.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = requestId,
                ["status"] = new JsonObject
                {
                    ["applications"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["appId"] = "CC1AD845",
                            ["sessionId"] = "session-1",
                            ["transportId"] = transportId
                        }
                    }
                }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));
    }

    private static async Task SendReceiverVolumeStatusAsync(
        FakeTransport transport,
        int requestId,
        float level,
        bool muted)
    {
        await transport.Receive.Writer.WriteAsync(Message(
            CastProtocolConstants.ReceiverNamespace,
            new JsonObject
            {
                ["type"] = "RECEIVER_STATUS",
                ["requestId"] = requestId,
                ["status"] = new JsonObject
                {
                    ["volume"] = new JsonObject
                    {
                        ["level"] = level,
                        ["muted"] = muted
                    }
                }
            }.ToJsonString(),
            CastConnection.ReceiverId,
            "sender-0"));
    }

    private static async Task SendMediaStatusAsync(
        FakeTransport transport,
        int requestId,
        int mediaSessionId,
        string playerState,
        double currentTime,
        string? idleReason = null)
    {
        var status = new JsonObject
        {
            ["mediaSessionId"] = mediaSessionId,
            ["playerState"] = playerState,
            ["currentTime"] = currentTime
        };
        if (idleReason is not null)
            status["idleReason"] = idleReason;
        await transport.Receive.Writer.WriteAsync(Message(
            CastProtocolConstants.MediaNamespace,
            new JsonObject
            {
                ["type"] = "MEDIA_STATUS",
                ["requestId"] = requestId,
                ["status"] = new JsonArray { status }
            }.ToJsonString(),
            "receiver-0",
            "sender-0"));
    }

    [Fact]
    public async Task FragmentedCastFramesAreReadCorrectly()
    {
        var message = new CastMessage
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = "sender-0",
            DestinationId = "receiver-0",
            Namespace = "urn:x-cast:test",
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8("fragmented")
        };
        var frame = CastFraming.Frame(message);
        await using var stream = new ChunkedStream(frame, 1);

        var parsed = await CastFraming.ReadFrameAsync(stream);

        Assert.Equal("fragmented", parsed.PayloadUtf8.ToStringUtf8());
    }

    [Fact]
    public void InvalidAndOversizedFrameLengthsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => CastFraming.ReadLength([0, 0, 0, 0]));
        Assert.Throws<InvalidDataException>(() => CastFraming.ReadLength([0x00, 0x40, 0x00, 0x01]));
    }

    [Fact]
    public void CastEndpointKeepsLogicalHostResolvedAddressesAndAdvertisedPort()
    {
        var endpoint = CastEndpoint.FromDiscovery(
            "Google-Home-Mini-061c5402b628af6c7c9ec6cee67a3461.local.",
            [IPAddress.Parse("192.168.4.70"), IPAddress.Parse("fe80::70")],
            32231,
            "device-1");

        Assert.Equal("Google-Home-Mini-061c5402b628af6c7c9ec6cee67a3461.local.", endpoint.MdnsHost);
        Assert.Equal("device-1", endpoint.DeviceId);
        Assert.Equal(32231, endpoint.Port);
        Assert.Equal("192.168.4.70", endpoint.ConnectionAddresses[0].ToString());
        Assert.Equal(2, endpoint.Addresses.Count);
    }

    [Fact]
    public async Task MultipleFramesCanBeReadBackToBack()
    {
        var first = CastFraming.Frame(new CastMessage
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = "sender-0",
            DestinationId = "receiver-0",
            Namespace = "urn:x-cast:test",
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8("one")
        });
        var second = CastFraming.Frame(new CastMessage
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = "sender-0",
            DestinationId = "receiver-0",
            Namespace = "urn:x-cast:test",
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8("two")
        });
        await using var stream = new MemoryStream(first.Concat(second).ToArray());

        Assert.Equal("one", (await CastFraming.ReadFrameAsync(stream)).PayloadUtf8.ToStringUtf8());
        Assert.Equal("two", (await CastFraming.ReadFrameAsync(stream)).PayloadUtf8.ToStringUtf8());
    }

    [Fact]
    public async Task EofDuringFrameIsRejected()
    {
        await using var stream = new MemoryStream([0, 0, 0, 5, 1, 2]);

        await Assert.ThrowsAsync<EndOfStreamException>(() => CastFraming.ReadFrameAsync(stream));
    }

    [Fact]
    public async Task TimedOutRequestDoesNotRemainPending()
    {
        var transport = new FakeTransport();
        await using var connection = new CastConnection(transport);
        await connection.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connection.RequestAsync(
                "urn:x-cast:test",
                new JsonObject { ["type"] = "GET_STATUS" },
                timeout: TimeSpan.FromMilliseconds(20)));
    }

    [Fact]
    public async Task ReceiverSessionDisposesItsSingleTransportExactlyOnce()
    {
        var transport = new FakeTransport();
        var factory = new FakeFactory(transport);
        var session = new CastReceiverSession(
            new CastEndpoint("192.168.4.70", 8009),
            factory);

        await session.ConnectAsync();
        await transport.Sent.Reader.ReadAsync();
        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.Equal(1, factory.ConnectCount);
        Assert.Equal(1, transport.DisposeCount);
    }

    private static CastMessage Message(
        string @namespace,
        string payload,
        string source,
        string destination) =>
        new()
        {
            ProtocolVersion = (CastMessage.Types.ProtocolVersion)0,
            SourceId = source,
            DestinationId = destination,
            Namespace = @namespace,
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = Google.Protobuf.ByteString.CopyFromUtf8(payload)
        };

    private sealed class FakeTransport : ICastTransport
    {
        public Channel<CastMessage> Receive { get; } = Channel.CreateUnbounded<CastMessage>();
        public ConcurrentQueue<CastMessage> SentMessages { get; } = new();
        public Channel<CastMessage> Sent { get; } = Channel.CreateUnbounded<CastMessage>();
        public int DisposeCount { get; private set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendAsync(CastMessage message, CancellationToken cancellationToken = default)
        {
            SentMessages.Enqueue(message);
            Sent.Writer.TryWrite(message);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }

        public Task<CastMessage> ReceiveAsync(CancellationToken cancellationToken = default) =>
            Receive.Reader.ReadAsync(cancellationToken).AsTask();
    }

    private sealed class FakeFactory(FakeTransport transport) : ICastTransportFactory
    {
        public int ConnectCount { get; private set; }

        public Task<ICastTransport> ConnectAsync(
            CastEndpoint endpoint,
            CancellationToken cancellationToken = default)
        {
            ConnectCount++;
            return Task.FromResult<ICastTransport>(transport);
        }
    }

    private sealed class FixedAddressSelector(IPAddress address) : ICastLocalAddressSelector
    {
        public IPAddress SelectAddress(IPAddress receiverAddress) => address;
    }

    private sealed class ChunkedStream(byte[] content, int chunkSize) : MemoryStream
    {
        private readonly byte[] content = content;
        private int offset;

        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, chunkSize), content.Length - offset);
            if (count <= 0)
                return 0;
            content.AsSpan(offset, count).CopyTo(buffer);
            offset += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));
    }
}

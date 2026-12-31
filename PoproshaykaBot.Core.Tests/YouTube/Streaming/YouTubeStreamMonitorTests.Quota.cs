using System.Net;
using System.Net.Http.Json;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Tests.Twitch.Helix;
using PoproshaykaBot.Core.Tests.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.Tests.YouTube.Streaming;

public partial class YouTubeStreamMonitorTests
{
    [TestCase(0, false, 0)]
    [TestCase(1, false, 60)]
    [TestCase(4, false, 100)]
    [TestCase(4, true, 140)]
    [Category("YouTubeQuotaBench")]
    public async Task Public_channels_share_only_background_video_requests_within_the_same_bot_account(
        int liveChannels, bool secondBot, int expectedRequests)
    {
        var start = _clock.UtcNow;
        var activeTimes = new List<DateTimeOffset>();
        var videoIds = new List<string>();
        using var handler = new StubHttpMessageHandler();
        using var monitor = CreatePublicMonitor(handler, liveChannels, secondBot, ids =>
        {
            if (ids.Contains("video-1"))
            {
                Assert.That(ids, Has.Length.EqualTo(1));
                activeTimes.Add(_clock.UtcNow);
            }
            videoIds.AddRange(ids);
            return SampleResponse(ids.Reverse(), start);
        });
        while (_clock.UtcNow < start.AddHours(1))
        {
            var delay = await monitor.PollOnceAsync(forceActiveSample: false, CancellationToken.None);
            Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
            _clock.UtcNow += delay;
        }
        var status = _governor.CaptureDiagnostics();
        var requests = handler.Requests.Count;
        var scenario = $"Четыре канала, в эфире {liveChannels}, ботов {(secondBot ? 2 : 1)}";
        await YouTubeQuotaBenchTests.ReportAsync(scenario, "По одному видео", videoIds.Count,
            videoIds.Count * YouTubeQuotaCosts.MonitoringPollUnits, period: "1 ч");
        await YouTubeQuotaBenchTests.ReportAsync(scenario, "Текущий", requests, status.CommittedUnits, period: "1 ч");
        Assert.That(requests, Is.EqualTo(expectedRequests));
        Assert.That(status.CommittedUnits, Is.EqualTo(requests));
        Assert.That(status.BotCommittedUnits, Is.EqualTo(requests));
        var diagnostics = monitor.CaptureDiagnostics();
        Assert.That(diagnostics.BatchedVideoRequests, Is.EqualTo(liveChannels == 4 ? 40 : 0));
        Assert.That(diagnostics.BatchedVideoIds - diagnostics.BatchedVideoRequests, Is.EqualTo(videoIds.Count - requests));
        if (requests > 0)
        {
            Assert.That(status.Methods!["videos.list"].Calls, Is.EqualTo(requests));
            Assert.That(activeTimes, Is.EqualTo(Enumerable.Range(0, 60).Select(i => start.AddMinutes(i))));
        }
        for (var i = 1; i <= 4; i++)
        {
            var snapshot = monitor.GetSnapshot(new ChannelKey(StreamingPlatform.YouTube, Channel(i)));
            Assert.That(snapshot.Status, Is.EqualTo(i <= liveChannels ? StreamStatus.Online : StreamStatus.Offline));
            Assert.That(snapshot.Stream?.Id, Is.EqualTo(i <= liveChannels ? $"video-{i}" : null));
            Assert.That(videoIds.Count(id => id == $"video-{i}"), Is.EqualTo(i > liveChannels ? 0 : i == 1 ? 60 : 40));
        }
    }

    [Test, Category("YouTubeQuotaBench")]
    public async Task Repeated_discovery_of_the_same_video_is_paid_once_and_only_its_channel_is_online()
    {
        using var handler = new StubHttpMessageHandler();
        using var monitor = CreatePublicMonitor(handler, 3, false,
            ids => SampleResponse(ids, _clock.UtcNow), duplicateVideo: true);
        await monitor.PollOnceAsync(false, CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
        Assert.That(monitor.GetSnapshot(new ChannelKey(StreamingPlatform.YouTube, Channel(2))).Stream!.Id, Is.EqualTo("video-2"));
        Assert.That(monitor.GetSnapshot(new ChannelKey(StreamingPlatform.YouTube, Channel(3))).Stream, Is.Null);
        Assert.That(monitor.CaptureDiagnostics().BatchedVideoRequests, Is.Zero);
    }

    [TestCase(51, 2)]
    [TestCase(52, 3)]
    [Category("YouTubeQuotaBench")]
    public async Task Background_groups_respect_the_video_limit(int channels, int requests)
    {
        var seen = new List<string>();
        using var handler = new StubHttpMessageHandler();
        using var monitor = CreatePublicMonitor(handler, channels, false, ids =>
        {
            Assert.That(ids, Has.Length.LessThanOrEqualTo(50));
            seen.AddRange(ids);
            return SampleResponse(ids.Reverse(), _clock.UtcNow);
        }, channels);
        await monitor.PollOnceAsync(false, CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(requests));
        Assert.That(seen, Is.EquivalentTo(Enumerable.Range(1, channels).Select(i => $"video-{i}")));
        Assert.That(monitor.GetSnapshot(new ChannelKey(StreamingPlatform.YouTube, Channel(channels))).Stream?.Id,
            Is.EqualTo($"video-{channels}"));
        Assert.That(_governor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(requests));
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("YouTubeQuotaBench")]
    public async Task Background_failure_or_missing_id_does_not_change_the_foreground_or_duplicate_queries(bool failed)
    {
        using var handler = new StubHttpMessageHandler();
        using var monitor = CreatePublicMonitor(handler, 4, false, ids =>
        {
            if (ids.Contains("video-1"))
            {
                return SampleResponse(ids, _clock.UtcNow);
            }
            return failed ? new(HttpStatusCode.ServiceUnavailable) : SampleResponse(["video-4", "video-9", "video-2"], _clock.UtcNow);
        });
        await monitor.PollOnceAsync(false, CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
        Assert.That(monitor.CurrentBroadcast!.LiveChatId, Is.EqualTo("chat-video-1"));
        Assert.That(monitor.CaptureDiagnostics().BatchedVideoRequests, Is.EqualTo(failed ? 0 : 1));
        for (var i = 2; i <= 4; i++)
        {
            var snapshot = monitor.GetSnapshot(new ChannelKey(StreamingPlatform.YouTube, Channel(i)));
            if (failed)
            {
                Assert.That(snapshot.Availability, Is.EqualTo(ChannelMonitoringAvailability.Unavailable));
            }
            else
            {
                Assert.That(snapshot.Stream?.Id, Is.EqualTo(i == 3 ? null : $"video-{i}"));
            }
        }
        await monitor.RefreshLiveSnapshotAsync();
        Assert.That(handler.Requests, Has.Count.EqualTo(3));
        Assert.That(HttpUtility.ParseQueryString(handler.Requests[^1].RequestUri!.Query)["id"], Is.EqualTo("video-1"));
    }

    [TestCase(429)]
    [TestCase(503)]
    [Category("YouTubeQuotaBench")]
    public async Task Background_retry_after_does_not_delay_other_video_requests(int status)
    {
        var start = _clock.UtcNow;
        var foreground = new List<DateTimeOffset>();
        var limited = new List<DateTimeOffset>();
        var other = new List<DateTimeOffset>();
        using var handler = new StubHttpMessageHandler();
        using var monitor = CreatePublicMonitor(handler, 4, true, ids =>
        {
            if (ids.Contains("video-2"))
            {
                Assert.That(ids, Is.EquivalentTo(new[] { "video-2", "video-3" }));
                limited.Add(_clock.UtcNow);
                return new((HttpStatusCode)status) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) } };
            }
            (ids.Contains("video-1") ? foreground : other).Add(_clock.UtcNow);
            return SampleResponse(ids, start);
        });
        while (_clock.UtcNow < start.AddMinutes(10))
        {
            var delay = await monitor.PollOnceAsync(forceActiveSample: false, CancellationToken.None);
            Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
            _clock.UtcNow += delay;
        }

        await YouTubeQuotaBenchTests.ReportAsync($"Четыре канала, фоновый HTTP {status}, Retry-After 300 с", "Текущий",
            handler.Requests.Count, _governor.CaptureDiagnostics().CommittedUnits);
        Assert.That(limited, Is.EqualTo(new[] { start, start.AddMinutes(5) }));
        Assert.That(foreground, Is.EqualTo(Enumerable.Range(0, 10).Select(i => start.AddMinutes(i))));
        Assert.That(other, Is.EqualTo(Enumerable.Range(0, 7).Select(i => start.AddSeconds(90 * i))));
        Assert.That(_governor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(19));
        Assert.That(monitor.CaptureDiagnostics().RetryAfterResponses, Is.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("YouTubeQuotaBench")]
    public async Task Broadcaster_retry_after_survives_wake_and_recovers_on_time(bool withCatalog)
    {
        var start = _clock.UtcNow;
        var catalog = withCatalog ? new ChannelCatalogStore(null, Path.Combine(_directory, "retry-channels.json")) : null;
        catalog?.Save(new()
        {
            Channels = [new() { Platform = StreamingPlatform.YouTube, ChannelId = ChannelId, IsConfigured = true, MonitoringEnabled = true }],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = ChannelId }],
        });
        var attempts = new List<DateTimeOffset>();
        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        using var monitor = new YouTubeStreamMonitor(_broadcastClient, resolver, _selectionStore, _authService,
            _settingsStore, _governor, _eventBus, _clock, NullLogger<YouTubeStreamMonitor>.Instance, catalog, _accountsStore);
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns(_ => Respond());
        _broadcastClient.ListActiveBroadcastsAsync(AuthContextIds.Default, Arg.Any<CancellationToken>()).Returns(_ => Respond());
        for (var i = 0; i <= 5; i++)
        {
            _clock.UtcNow = start.AddMinutes(i);
            var delay = await monitor.PollOnceAsync(false, CancellationToken.None);
            if (i < 5)
            {
                Assert.That(delay, Is.EqualTo(TimeSpan.FromMinutes(5 - i)));
            }
        }
        Assert.That(attempts, Is.EqualTo(new[] { start, start.AddMinutes(5) }));
        Assert.That(monitor.CaptureDiagnostics().RetryAfterResponses, Is.EqualTo(1));
        Assert.That(monitor.CurrentBroadcast!.LiveChatId, Is.EqualTo("chat"));

        YouTubeBroadcastSummary[] Respond()
        {
            attempts.Add(_clock.UtcNow);
            if (_clock.UtcNow < start.AddMinutes(5))
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.Transient, "503") { RetryAfter = new(start.AddMinutes(5)) };
            }
            return [BuildBroadcast("vid", "chat", "Live") with { DiscoveredViewers = 12 }];
        }
    }

    private YouTubeStreamMonitor CreatePublicMonitor(StubHttpMessageHandler handler, int liveChannels, bool secondBot,
        Func<string[], HttpResponseMessage> respond, int channelCount = 4, bool duplicateVideo = false)
    {
        static string Context(int i, bool second) => second && i == 4 ? "second-bot" : AuthContextIds.Default;
        var roleAuth = new RoleAwareStubAuthService();
        var discovery = Substitute.For<IYouTubePublicLiveDiscoveryClient>();
        var catalogStore = new ChannelCatalogStore(null, Path.Combine(_directory, "public-channels.json"));
        var channels = new List<ChannelCatalogEntry>();
        for (var i = 1; i <= channelCount; i++)
        {
            var id = Channel(i);
            var context = Context(i, secondBot);
            channels.Add(new()
            {
                Platform = StreamingPlatform.YouTube, ChannelId = id, DisplayName = id, IsConfigured = true,
                MonitoringEnabled = true, BotContextId = context,
            });
            roleAuth.SetToken(PlatformAuthRole.Bot, context, $"token-{context}");
            var video = duplicateVideo && i == 3 ? "video-2" : $"video-{i}";
            discovery.FindActiveLiveVideoAsync(id, Arg.Any<CancellationToken>()).Returns(i <= liveChannels
                ? new YouTubePublicLiveVideo(video, id, id, "Live", _clock.UtcNow) : null);
        }
        catalogStore.Save(new()
        {
            Channels = channels,
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = Channel(1) }],
        });
        handler.Responder = request =>
        {
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo("/youtube/v3/videos"));
            var ids = HttpUtility.ParseQueryString(request.RequestUri.Query)["id"]!.Split(',');
            foreach (var video in ids)
            {
                Assert.That(PlatformAuthRequestOptions.CurrentContextId, Is.EqualTo(Context(ChannelIndex(video), secondBot)));
            }
            return respond(ids);
        };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(YouTubeEndpoints.BotApiHttpClient).Returns(_ =>
            new HttpClient(handler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });
        var client = new YouTubeLiveBroadcastClient(factory, _governor, NullLogger<YouTubeLiveBroadcastClient>.Instance);
        var resolver = new YouTubeTargetChannelResolver(client, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        return new(client, resolver, _selectionStore, roleAuth, _settingsStore, _governor, _eventBus, _clock,
            NullLogger<YouTubeStreamMonitor>.Instance, catalogStore, _accountsStore, publicDiscovery: discovery);
    }

    private static string Channel(int index) => $"UC{index:D22}";

    private static int ChannelIndex(string videoId) =>
        int.Parse(videoId.AsSpan("video-".Length), System.Globalization.CultureInfo.InvariantCulture);

    private static HttpResponseMessage SampleResponse(IEnumerable<string> ids, DateTimeOffset start) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                items = ids.Select(id => new
                {
                    id,
                    snippet = new { channelId = Channel(ChannelIndex(id)), title = $"Live {id}" },
                    liveStreamingDetails = new { actualStartTime = start, activeLiveChatId = $"chat-{id}", concurrentViewers = "12" },
                }),
            }),
        };
}

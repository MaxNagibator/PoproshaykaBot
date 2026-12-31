using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Chat.Handlers;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Di;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Statistics;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Infrastructure.Logging;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Tests.Debugging;
using PoproshaykaBot.Core.Tests.Fakes;
using PoproshaykaBot.Core.Tests.Polls;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Twitch.GameArt;
using PoproshaykaBot.Core.Update;
using PoproshaykaBot.Core.Users.Avatars;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Grpc.Core;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;

namespace PoproshaykaBot.Core.Tests.YouTube.Chat;

[TestFixture]
public sealed class YouTubeChatIngestionTransportTests : YouTubeChatIngestionTestFixture
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Idle_rest_fallback_reduces_requests_and_resumes_at_the_server_interval(bool wakeEveryFiveSeconds)
    {
        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);
        var stream = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2 blocked"));
        var calls = 0;
        var active = false;
        var serverInterval = TimeSpan.FromSeconds(5);
        var poll = new FakePollingClient((_, token) =>
        {
            Assert.That(token, Is.EqualTo(calls == 0 ? null : $"page-{calls}"));
            calls++;
            return Task.FromResult(new YouTubeLiveChatBatch(
                active ? [TextItem($"live-{calls}", _clock.UtcNow.AddSeconds(1), "новое сообщение")] : [],
                $"page-{calls}", serverInterval, null));
        });
        using var ingestion = CreateIngestion(stream, poll);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        var end = _clock.UtcNow.AddMinutes(5);
        var nextRead = _clock.UtcNow;
        while (_clock.UtcNow < end)
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay, Is.GreaterThanOrEqualTo(serverInterval));
            nextRead = _clock.UtcNow + delay;
            _clock.UtcNow += wakeEveryFiveSeconds ? serverInterval : delay;
        }

        await TestContext.Out.WriteLineAsync($"REST calls in 5 minutes: {calls}");
        var status = ingestion.CaptureDiagnostics();
        Assert.That(status.TransportTime![YouTubeChatTransport.RestPolling], Is.GreaterThanOrEqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(status.TransportReasons!["gRPC.TransportUnsupported"], Is.EqualTo(1));
        Assert.That(calls, Is.LessThanOrEqualTo(13));
        _clock.UtcNow = nextRead;
        active = true;
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(serverInterval));
        Assert.That(received, Has.Count.EqualTo(1));
        var afterMessage = calls;
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(serverInterval));
        Assert.That(calls, Is.EqualTo(afterMessage));
        _clock.UtcNow += serverInterval;
        active = false;
        serverInterval = TimeSpan.FromSeconds(45);
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(serverInterval));
    }

    [Test]
    public async Task Repeated_short_streams_keep_the_reconnect_delay_across_early_wakeups()
    {
        var calls = 0;
        var stream = new FakeStreamClient(_ =>
        {
            calls++;
            return [];
        });
        using var ingestion = CreateIngestion(stream, new FakePollingClient((_, _) => throw new AssertionException("REST")));

        foreach (var seconds in new[] { 2, 2, 5, 15, 30 })
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(seconds)));
            if (seconds >= 5)
            {
                var previous = calls;
                _clock.UtcNow += TimeSpan.FromSeconds(1);
                delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
                Assert.That(calls, Is.EqualTo(previous));
                Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(seconds - 1)));
            }
            _clock.UtcNow += delay;
        }
        Assert.That(calls, Is.EqualTo(5));
    }

    [Test]
    public async Task Streams_Across_Cursor_Reconnect_And_Switches_To_Rest_On_TransportUnsupported()
    {
        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);

        var streamCall = 0;
        var streamTokens = new List<string?>();
        var streamClient = new FakeStreamClient(token =>
        {
            streamCall++;
            streamTokens.Add(token);

            if (streamCall == 1)
            {
                return
                [
                    new YouTubeLiveChatBatch(
                        [
                            TextItem("old-1", _clock.UtcNow.AddSeconds(-5), "old command !ping"),
                            TextItem("live-1", _clock.UtcNow.AddSeconds(1), "first live"),
                        ],
                        "tok-1",
                        TimeSpan.FromSeconds(5),
                        null),
                ];
            }

            throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2 blocked");
        });

        string? restTokenReceived = null;
        var pollingClient = new FakePollingClient((_, pageToken) =>
        {
            restTokenReceived = pageToken;
            return Task.FromResult(new YouTubeLiveChatBatch(
                [
                    TextItem("live-1", _clock.UtcNow.AddSeconds(1), "duplicate should drop"),
                    TextItem("live-2", _clock.UtcNow.AddSeconds(2), "from rest fallback"),
                ],
                "tok-2",
                TimeSpan.FromSeconds(5),
                null));
        });

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        var diag = ingestion.CaptureDiagnostics();

        Assert.Multiple(() =>
        {
            Assert.That(streamTokens, Is.EqualTo(new string?[] { null, "tok-1" }));
            Assert.That(restTokenReceived, Is.EqualTo("tok-1"));
            Assert.That(received.Select(static r => r.Message.Message), Is.EqualTo(new[] { "first live", "from rest fallback" }));
            Assert.That(diag.Transport, Is.EqualTo(YouTubeChatTransport.RestPolling));
            Assert.That(diag.ReceivedMessages, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task QuotaExceeded_On_StreamList_Does_Not_Fall_Back_To_Rest()
    {
        var streamClient = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.QuotaExceeded, "quotaExceeded", "quotaExceeded"));
        var restCalled = false;
        var pollingClient = new FakePollingClient((_, _) =>
        {
            restCalled = true;
            return Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null));
        });

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        var diag = ingestion.CaptureDiagnostics();

        Assert.Multiple(() =>
        {
            Assert.That(restCalled, Is.False);
            Assert.That(diag.State, Is.EqualTo(ConnectionState.Disconnected));
            Assert.That(diag.Issue, Is.EqualTo(ChatReadIssue.QuotaExhausted));
            Assert.That(_quotaGovernor.CaptureDiagnostics().ExhaustedByServer, Is.True);
        });
    }

    [Test]
    public async Task InvalidPageToken_Publishes_GapEvent_And_Resets_Cursor_Without_Replaying_Seen_Items()
    {
        var gaps = new List<ChatReadingGapDetected>();
        var received = new List<RawChatMessageReceived>();
        using var gSub = _eventBus.Subscribe<ChatReadingGapDetected>(gaps.Add);
        using var rSub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);

        var call = 0;
        var streamClient = new FakeStreamClient(_ =>
        {
            call++;

            if (call == 1)
            {
                return
                [
                    new YouTubeLiveChatBatch(
                        [TextItem("live-1", _clock.UtcNow, "before gap")],
                        "tok-1",
                        TimeSpan.FromSeconds(5),
                        null),
                ];
            }

            if (call == 2)
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.InvalidPageToken, "expired", "pageTokenInvalid");
            }

            _clock.UtcNow = _clock.UtcNow.AddSeconds(10);
            return
            [
                new YouTubeLiveChatBatch(
                    [
                        TextItem("live-1", _clock.UtcNow.AddSeconds(-10), "before gap"),
                        TextItem("live-2", _clock.UtcNow, "after gap"),
                    ],
                    "tok-2",
                    TimeSpan.FromSeconds(5),
                    null),
            ];
        });

        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        _clock.UtcNow = _clock.UtcNow.AddSeconds(5);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(gaps, Has.Count.EqualTo(1));
            Assert.That(ingestion.CaptureDiagnostics().GapCount, Is.EqualTo(1));
            Assert.That(received.Select(static r => r.Message.Message), Is.EqualTo(new[] { "before gap", "after gap" }));
        });
    }

    [Test]
    public async Task RestPollingClient_Parses_Messages_And_Enforces_5s_Floor()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(YouTubeEndpoints.BotApiHttpClient).Returns(_ => new HttpClient(new StaticJsonHandler(
            """
            {
              "nextPageToken": "rest-tok",
              "pollingIntervalMillis": 1200,
              "items": [
                {
                  "id": "yt-rest-1",
                  "snippet": {
                    "type": "textMessageEvent",
                    "publishedAt": "2026-11-15T20:00:05Z",
                    "textMessageDetails": { "messageText": "hello rest" }
                  },
                  "authorDetails": {
                    "channelId": "UCu1",
                    "displayName": "Viewer",
                    "isChatOwner": false,
                    "isChatModerator": true,
                    "isChatSponsor": false
                  }
                }
              ]
            }
            """))
        {
            BaseAddress = YouTubeEndpoints.RestApiBaseUri,
        });

        var client = new YouTubeRestLiveChatPollingClient(factory, _quotaGovernor);
        var batch = await client.ListMessagesAsync("chat-1", null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(batch.NextPageToken, Is.EqualTo("rest-tok"));
            Assert.That(batch.PollingInterval, Is.EqualTo(TimeSpan.FromSeconds(5)));
            Assert.That(batch.Items, Has.Count.EqualTo(1));
            Assert.That(batch.Items[0].MessageText, Is.EqualTo("hello rest"));
            Assert.That(batch.Items[0].Author.IsChatModerator, Is.True);
            Assert.That(_quotaGovernor.CaptureDiagnostics().BotCommittedUnits, Is.EqualTo(5));
        });
    }

    [Test]
    public async Task Expired_Bot_Token_Refreshes_And_Allows_Chat_Ingestion()
    {
        _settingsStore.Save(new YouTubeSettings
        {
            Enabled = true,
            ProjectId = "proj",
            ClientId = "yt-client",
            Channel = ChannelId,
        });
        _accountsStore.SaveAll(
            "yt-secret",
            new YouTubeAccountSettings
            {
                ChannelId = "UCbot0000000000000000001",
                ChannelTitle = "YTBot",
                AccessToken = "expired-bot",
                RefreshToken = "bot-refresh",
                AccessTokenExpiresAt = _clock.UtcNow.AddMinutes(-10),
            },
            new YouTubeAccountSettings
            {
                ChannelId = ChannelId,
                ChannelTitle = "YTBroadcaster",
                AccessToken = "broadcaster-ok",
                RefreshToken = "broadcaster-refresh",
                AccessTokenExpiresAt = _clock.UtcNow.AddHours(1),
            });

        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new StaticJsonHandler(
            """{"access_token":"fresh-bot-token","expires_in":3600,"token_type":"Bearer"}""")));

        var options = new YouTubeOAuthOptions
        {
            AuthorizationEndpoint = "http://auth.local/o/oauth2/v2/auth",
            TokenEndpoint = "http://token.local/token",
            ChannelsEndpoint = "http://api.local/youtube/v3/channels",
        };
        var statusReporter = new YouTubeOAuthStatusReporter(NullLogger<YouTubeOAuthStatusReporter>.Instance);
        var tokenClient = new YouTubeOAuthTokenClient(httpFactory, options, NullLogger<YouTubeOAuthTokenClient>.Instance);
        var accountWriter = new YouTubeOAuthAccountWriter(_accountsStore, _eventBus, statusReporter, _clock, NullLogger<YouTubeOAuthAccountWriter>.Instance);
        using var refresher = new YouTubeOAuthTokenRefresher(
            tokenClient,
            accountWriter,
            statusReporter,
            _accountsStore,
            _settingsStore,
            options,
            _eventBus,
            _clock,
            NullLogger<YouTubeOAuthTokenRefresher>.Instance);

        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);

        var streamClient = new FakeStreamClient(_ =>
        [
            new YouTubeLiveChatBatch(
                [TextItem("fresh-1", _clock.UtcNow.AddSeconds(1), "after refresh")],
                "tok-1",
                TimeSpan.FromSeconds(5),
                null),
        ]);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = new YouTubeChatIngestionService(
            streamClient,
            pollingClient,
            new YouTubeChatMessageMapper(),
            _streamMonitor,
            _sessionContext,
            new RefresherAdapter(refresher, accountWriter),
            _accountsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeChatIngestionService>.Instance);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(_accountsStore.Load(PlatformAuthRole.Bot).AccessToken, Is.EqualTo("fresh-bot-token"));
            Assert.That(received.Select(static r => r.Message.Message), Is.EqualTo(new[] { "after refresh" }));
        });
    }

    [Test]
    public async Task LocalQuotaBudgetReached_Does_Not_Mark_Server_Exhausted_And_IsConnected_Follows_State()
    {
        var streamClient = new FakeStreamClient(_ =>
            throw new YouTubeApiException(YouTubeApiErrorKind.LocalQuotaBudgetReached, "budget", "localBudgetReached"));
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.StartAsync(new Progress<string>(_ => { }), CancellationToken.None);
        await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        var diag = ingestion.CaptureDiagnostics();

        Assert.Multiple(() =>
        {
            Assert.That(diag.State, Is.EqualTo(ConnectionState.Disconnected));
            Assert.That(diag.Issue, Is.EqualTo(ChatReadIssue.QuotaExhausted));
            Assert.That(ingestion.IsConnected, Is.False);
            Assert.That(_quotaGovernor.CaptureDiagnostics().ExhaustedByServer, Is.False);
        });
    }

    [Test]
    public async Task Documented_Grpc_ResourceExhausted_Throttle_Does_Not_Exhaust_Daily_Quota()
    {
        var streamClient = new FakeStreamClient(_ =>
            throw YouTubeErrorClassifier.FromRpcException(
                new RpcException(new Status(StatusCode.ResourceExhausted, "Resource has been exhausted (e.g. check quota)")),
                "StreamList"));
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
        var diag = ingestion.CaptureDiagnostics();

        Assert.Multiple(() =>
        {
            Assert.That(_quotaGovernor.CaptureDiagnostics().ExhaustedByServer, Is.False);
            Assert.That(diag.State, Is.EqualTo(ConnectionState.Reconnecting));
            Assert.That(diag.Issue, Is.EqualTo(ChatReadIssue.TransientError));
            Assert.That(diag.Transport, Is.Not.EqualTo(YouTubeChatTransport.RestPolling));
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(5)));
        });
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RefresherAdapter(
        YouTubeOAuthTokenRefresher refresher,
        YouTubeOAuthAccountWriter accountWriter) : IPlatformAuthService
    {
        public StreamingPlatform Platform => StreamingPlatform.YouTube;

        public bool HasUsableAccessToken(PlatformAuthRole role) => refresher.HasUsableAccessToken(role);

        public ValueTask<string?> GetAccessTokenAsync(PlatformAuthRole role, bool forceRefresh = false, CancellationToken ct = default)
            => refresher.GetAccessTokenAsync(role, forceRefresh, ct);

        public bool TryClearAccessToken(PlatformAuthRole role, string failedAccessToken)
            => accountWriter.TryClearAccessToken(role, failedAccessToken);

        public void ResetRetryState(PlatformAuthRole role)
            => refresher.ResetRetryState(role);
    }
}

using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Tests.Twitch.Helix;
using PoproshaykaBot.Core.Tests.YouTube.Fixtures;
using PoproshaykaBot.Core.Tests.YouTube.Quota;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Helix;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Net;
using System.Text.Json;

namespace PoproshaykaBot.Core.Tests.Chat;

[TestFixture, Category("YouTubeQuotaBench")]
public sealed class ChatPlatformActionsTests
{
    [TestCase(true, ChatModerationOutcome.Confirmed, 1)]
    [TestCase(true, ChatModerationOutcome.Denied, 2)]
    [TestCase(false, ChatModerationOutcome.Confirmed, 2)]
    public async Task Overlapping_actions_join_but_only_terminal_success_is_remembered(
        bool terminal, ChatModerationOutcome outcome, int expectedCalls)
    {
        var quota = Substitute.For<IYouTubeQuotaGovernor>();
        var guard = new YouTubeWriteGuard(quota);
        var key = new YouTubeWriteGuard.Key(new("owner", PlatformAuthRole.Broadcaster, "context"),
            "chat", terminal ? "Delete" : "Ban", "id");
        var pending = new TaskCompletionSource<ChatModerationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<ChatModerationOutcome> SendAsync()
        {
            calls++;
            return pending.Task;
        }

        var first = guard.RunAsync(key, terminal, SendAsync, CancellationToken.None);
        var second = guard.RunAsync(key, terminal, SendAsync, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var cancelled = guard.RunAsync(key, terminal, SendAsync, cancel.Token);
        await cancel.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(async () => await cancelled);
        Assert.That(calls, Is.EqualTo(1));
        pending.SetResult(outcome);
        Assert.That(await Task.WhenAll(first, second), Is.All.EqualTo(outcome));
        Assert.That(await guard.RunAsync(key, terminal, SendAsync, CancellationToken.None), Is.EqualTo(outcome));
        Assert.That(calls, Is.EqualTo(expectedCalls));
        await guard.RunAsync(key with { ChatId = "other" }, terminal, SendAsync, CancellationToken.None);
        Assert.That(calls, Is.EqualTo(expectedCalls + 1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task YouTubePollRequestsUseExactActiveChatAndVerifiedOwner(bool start)
    {
        using var handler = StubHttpMessageHandler.ReturnsJson(HttpStatusCode.OK, """
            {"id":"poll/id","snippet":{"type":"pollEvent","pollDetails":{"metadata":{
              "questionText":"Что дальше?","options":[{"optionText":"А","tally":"12"},{"optionText":"Б","tally":"7"}]
            }}}}
            """);
        using var chat = new ActiveChat(handler);
        var pollTarget = chat.Requests.GetYouTubePollTarget();
        Assert.That(pollTarget, Is.Not.Null);
        Assert.That(pollTarget.LiveChatId, Is.EqualTo("live-chat"));
        Assert.That(await SubmitAsync(pollTarget), Is.EqualTo(ChatModerationOutcome.Denied));
        chat.Authorize(Task.FromResult<string?>("fixture"));
        var confirmed = await SubmitAsync(pollTarget);
        Assert.That(confirmed, Is.EqualTo(ChatModerationOutcome.Confirmed));
        if (!start)
        {
            Assert.That(await SubmitAsync(pollTarget), Is.EqualTo(ChatModerationOutcome.Confirmed));
            Assert.That(chat.Governor.CaptureDiagnostics().DuplicateWrites, Is.EqualTo(1));
        }
        var method = start ? "liveChatMessages.insert (poll)" : "liveChatMessages.transition";
        Assert.That(chat.Governor.CaptureDiagnostics().Methods![method].Calls, Is.EqualTo(1));
        Assert.That(chat.Governor.CaptureDiagnostics().BroadcasterCommittedUnits, Is.EqualTo(20));
        Assert.That(chat.Published.Single().Message.ActivePollId, Is.EqualTo(start ? "poll/id" : null));
        Assert.That(chat.Published.Single().Message.ChatSessionId, Is.EqualTo("live-chat"));
        Assert.That(handler.Requests.Single().Method, Is.EqualTo(HttpMethod.Post));
        if (start)
        {
            Assert.That(handler.Requests.Single().RequestUri!.PathAndQuery, Is.EqualTo("/youtube/v3/liveChat/messages?part=snippet"));
            using var payload = JsonDocument.Parse(handler.RequestBodies.Single()!);
            var snippet = payload.RootElement.GetProperty("snippet");
            Assert.That(snippet.GetProperty("liveChatId").GetString(), Is.EqualTo("live-chat"));
            Assert.That(snippet.GetProperty("type").GetString(), Is.EqualTo("pollEvent"));
            Assert.That(snippet.GetProperty("pollDetails").GetProperty("metadata").GetProperty("options").GetArrayLength(), Is.EqualTo(2));
        }
        else
        {
            Assert.That(handler.Requests.Single().RequestUri!.PathAndQuery,
                Is.EqualTo("/youtube/v3/liveChat/messages/transition?id=poll%2Fid&status=closed&part=snippet"));
        }

        var next = chat.Broadcast.CurrentBroadcast! with { LiveChatId = "new-live-chat" };
        chat.Broadcast.CurrentBroadcast.Returns(next);
        Assert.That(await SubmitAsync(pollTarget), Is.EqualTo(ChatModerationOutcome.Unavailable));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(chat.Published, Has.Count.EqualTo(1));

        await YouTubeQuotaBenchTests.ReportAsync(start ? "Создание опроса" : "Два закрытия одного опроса",
            method, handler.Requests.Count, chat.Governor.CaptureDiagnostics().CommittedUnits, period: "Эпизод");

        async Task<ChatModerationOutcome> SubmitAsync(YouTubePollTarget destination) => start
            ? await chat.Requests.CreateYouTubePollAsync(destination, "Что дальше?", ["А", "Б"], CancellationToken.None)
            : await chat.Requests.CloseYouTubePollAsync(destination, "poll/id", CancellationToken.None);
    }

    [TestCase(ChatModerationRequestKind.Ban, "Два одновременных бана", 200)]
    [TestCase(ChatModerationRequestKind.Timeout, "Два одновременных тайм-аута", 200)]
    [TestCase(ChatModerationRequestKind.Delete, "Три удаления одного сообщения", 20)]
    public async Task Simultaneous_moderation_is_charged_once(ChatModerationRequestKind kind, string scenario, int cost)
    {
        using var handler = StubHttpMessageHandler.ReturnsStatus(HttpStatusCode.OK);
        using var chat = new ActiveChat(handler);
        Assert.That(await chat.ApplyAsync(kind), Is.EqualTo(ChatModerationOutcome.Denied));
        var local = chat.Governor.CaptureDiagnostics();
        Assert.That(handler.Requests, Is.Empty);
        Assert.That(local.CommittedUnits, Is.Zero);
        Assert.That(local.ReservedUnits, Is.Zero);

        var (outcomes, reserved) = await chat.ApplyTwiceAsync(kind);
        Assert.That(reserved, Is.EqualTo(cost));
        Assert.That(outcomes, Is.All.EqualTo(ChatModerationOutcome.Confirmed));

        var delete = kind == ChatModerationRequestKind.Delete;
        if (delete)
        {
            Assert.That(await chat.ApplyAsync(kind), Is.EqualTo(ChatModerationOutcome.Confirmed));
        }
        var method = delete ? "liveChatMessages.delete" : "liveChatBans.insert";
        var quota = chat.Governor.CaptureDiagnostics();
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(handler.Requests.Single().Method, Is.EqualTo(delete ? HttpMethod.Delete : HttpMethod.Post));
        Assert.That(quota.Methods![method].Calls, Is.EqualTo(1));
        Assert.That(quota.BroadcasterCommittedUnits, Is.EqualTo(cost));
        Assert.That(quota.DuplicateWrites, Is.EqualTo(delete ? 2 : 1));
        Assert.That(quota.ReservedUnits, Is.Zero);
        await YouTubeQuotaBenchTests.ReportAsync(scenario, method, handler.Requests.Count, quota.CommittedUnits, period: "Эпизод");
        if (kind == ChatModerationRequestKind.Ban)
        {
            await YouTubeQuotaBenchTests.ReportAsync("Бан без токена", "До сети", 0, local.CommittedUnits, period: "Эпизод");
        }
    }

    [TestCase(HttpStatusCode.Unauthorized, ChatModerationOutcome.Denied, 1)]
    [TestCase(HttpStatusCode.OK, ChatModerationOutcome.Confirmed, 200)]
    public async Task Ban_with_interrupted_body_keeps_http_status_and_cost(
        HttpStatusCode status, ChatModerationOutcome outcome, int expectedUnits)
    {
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => new(status) { Content = new InterruptedContent() },
        };
        using var chat = new ActiveChat(handler);
        chat.Authorize(Task.FromResult<string?>("fixture"));
        var result = await chat.ApplyAsync(ChatModerationRequestKind.Ban);
        var quota = chat.Governor.CaptureDiagnostics();
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(result, Is.EqualTo(outcome));
        Assert.That(quota.CommittedUnits, Is.EqualTo(expectedUnits));
        Assert.That(quota.ReservedUnits, Is.Zero);
        Assert.That(quota.Methods!["liveChatBans.insert"].MinimumCostCalls, Is.EqualTo(expectedUnits == 1 ? 1 : 0));
        await YouTubeQuotaBenchTests.ReportAsync("Бан, обрыв после заголовков", $"HTTP {(int)status}",
            handler.Requests.Count, quota.CommittedUnits, period: "Эпизод");
    }

    [Test]
    public async Task Confirmed_poll_closure_with_missing_details_is_not_replayed()
    {
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => new(HttpStatusCode.OK) { Content = new InterruptedContent() },
        };
        using var chat = new ActiveChat(handler);
        chat.Authorize(Task.FromResult<string?>("fixture"));
        var target = chat.Requests.GetYouTubePollTarget()!;
        for (var i = 0; i < 2; i++)
        {
            Assert.That(await chat.Requests.CloseYouTubePollAsync(target, "poll", CancellationToken.None),
                Is.EqualTo(ChatModerationOutcome.Confirmed));
        }
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(chat.Governor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(20));
        Assert.That(chat.Published, Is.Empty);
    }

    private sealed class ActiveChat : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("youtube-chat-actions");
        private readonly YouTubeQuotaStore _quotaStore;
        private readonly OwnerAuth _auth = new();
        private readonly BroadcasterYouTubeAuthHandler _authHandler;
        private readonly IDisposable _subscription;
        public IYouTubeActiveBroadcastSource Broadcast { get; } = Substitute.For<IYouTubeActiveBroadcastSource>();
        public ChatModerationRequests Requests { get; }
        public List<RawChatMessageReceived> Published { get; } = [];
        public YouTubeQuotaGovernor Governor { get; }

        public ActiveChat(HttpMessageHandler handler)
        {
            string FilePath(string name) => Path.Combine(_directory.FullName, name);

            var catalog = new ChannelCatalogStore(filePath: FilePath("channels.json"));
            catalog.Save(new()
            {
                Channels =
                [
                    new() { Platform = StreamingPlatform.YouTube, ChannelId = "UCowner", DisplayName = "Канал", IsConfigured = true,
                        BroadcasterAccountId = "UCowner", BroadcasterContextId = "owner-context", BroadcasterVerifiedSubjectId = "UCowner" },
                ],
                Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UCowner" }],
            });

            var accounts = new YouTubeAccountsStore(filePath: FilePath("youtube-accounts.json"));
            accounts.UpsertContexts([(PlatformAuthRole.Broadcaster, "owner-context", "Канал",
                new YouTubeAccountSettings { ChannelId = "UCowner", AccessToken = "fixture", StoredScopes = [YouTubeScopes.ForceSsl] })]);
            var broadcast = Broadcast;
            var current = new YouTubeBroadcastSummary("video", "UCowner", "Канал", "live-chat", "Эфир", DateTimeOffset.UtcNow);
            broadcast.CurrentBroadcast.Returns(current);
            var target = Substitute.For<ITargetChannelProvider>();
            target.Current.Returns(new TargetChannelState("Канал", "Канал", false, true));

            var quotaSettings = new YouTubeSettingsStore(filePath: FilePath("youtube.json"));
            quotaSettings.Save(new YouTubeSettings { Enabled = true, ProjectId = "fixture", DailyQuotaBudget = 10_000 });
            _quotaStore = new YouTubeQuotaStore(NullLogger<YouTubeQuotaStore>.Instance, FilePath("quota.json"));
            Governor = new YouTubeQuotaGovernor(_quotaStore, quotaSettings, TimeProvider.System, NullLogger<YouTubeQuotaGovernor>.Instance);
            _authHandler = new BroadcasterYouTubeAuthHandler(_auth,
                NullLogger<BroadcasterYouTubeAuthHandler>.Instance, accounts) { InnerHandler = handler };
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(YouTubeEndpoints.BroadcasterApiHttpClient).Returns(_ =>
                new HttpClient(_authHandler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });

            var channels = new PlatformChannelRegistry();
            var authorization = new TwitchChannelAuthorization(new AccountsStore(filePath: FilePath("accounts.json")), catalog, channels, target);
            var events = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            _subscription = events.Subscribe<RawChatMessageReceived>(message => Published.Add(message));
            Requests = new ChatModerationRequests(catalog, channels, target, authorization,
                Substitute.For<ITwitchHelixClient>(), Substitute.For<ITwitchHelixClient>(), broadcast, accounts, Governor,
                factory, events, TimeProvider.System, NullLogger<ChatModerationRequests>.Instance);
        }

        public void Authorize(Task<string?> token) => _auth.Token = token;

        public async Task<(ChatModerationOutcome[] Outcomes, int Reserved)> ApplyTwiceAsync(ChatModerationRequestKind kind)
        {
            var token = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Authorize(token.Task);
            var both = Task.WhenAll(ApplyAsync(kind), ApplyAsync(kind));
            var reserved = Governor.CaptureDiagnostics().ReservedUnits;
            token.SetResult("fixture");
            return (await both, reserved);
        }

        public Task<ChatModerationOutcome> ApplyAsync(ChatModerationRequestKind kind) =>
            Requests.ApplyAsync(new(new(StreamingPlatform.YouTube, "UCowner"), "Канал", "live-chat", "viewer", "message"),
                kind, CancellationToken.None);

        public void Dispose()
        {
            _subscription.Dispose();
            _authHandler.Dispose();
            _quotaStore.Dispose();
            _directory.Delete(recursive: true);
        }
    }

    private sealed class OwnerAuth : IPlatformAuthService
    {
        public Task<string?> Token { get; set; } = Task.FromResult<string?>(null);
        public StreamingPlatform Platform => StreamingPlatform.YouTube;
        public ValueTask<string?> GetAccessTokenAsync(PlatformAuthRole role, bool forceRefresh = false, CancellationToken ct = default)
            => throw new AssertionException("Не передан контекст владельца.");

        public ValueTask<string?> GetAccessTokenAsync(PlatformAuthRole role, string? contextId,
            bool forceRefresh = false, CancellationToken ct = default)
        {
            Assert.That(role, Is.EqualTo(PlatformAuthRole.Broadcaster));
            Assert.That(contextId, Is.EqualTo("owner-context"));
            return new(Token);
        }

        public bool HasUsableAccessToken(PlatformAuthRole role) => true;
        public bool TryClearAccessToken(PlatformAuthRole role, string failedAccessToken) => false;
        public void ResetRetryState(PlatformAuthRole role) { }
    }
}

using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Tests.Twitch.Helix;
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

[TestFixture]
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
        var directory = Directory.CreateTempSubdirectory("youtube-poll-actions");
        try
        {
            string FilePath(string name) => Path.Combine(directory.FullName, name);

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
            var broadcast = Substitute.For<IYouTubeActiveBroadcastSource>();
            var current = new YouTubeBroadcastSummary("video", "UCowner", "Канал", "live-chat", "Эфир", DateTimeOffset.UtcNow);
            broadcast.CurrentBroadcast.Returns(current);
            var target = Substitute.For<ITargetChannelProvider>();
            target.Current.Returns(new TargetChannelState("Канал", "Канал", false, true));

            var quotaSettings = new YouTubeSettingsStore(filePath: FilePath("youtube.json"));
            quotaSettings.Save(new YouTubeSettings { Enabled = true, ProjectId = "fixture", DailyQuotaBudget = 10_000 });
            using var quotaStore = new YouTubeQuotaStore(NullLogger<YouTubeQuotaStore>.Instance, FilePath("quota.json"));
            var governor = new YouTubeQuotaGovernor(quotaStore, quotaSettings, TimeProvider.System, NullLogger<YouTubeQuotaGovernor>.Instance);
            using var handler = StubHttpMessageHandler.ReturnsJson(HttpStatusCode.OK, """
                {"id":"poll/id","snippet":{"type":"pollEvent","pollDetails":{"metadata":{
                  "questionText":"Что дальше?","options":[{"optionText":"А","tally":"12"},{"optionText":"Б","tally":"7"}]
                }}}}
                """);
            var factory = Substitute.For<IHttpClientFactory>();

            var channels = new PlatformChannelRegistry();
            var authorization = new TwitchChannelAuthorization(new AccountsStore(filePath: FilePath("accounts.json")), catalog, channels, target);
            var events = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var published = new List<RawChatMessageReceived>();
            using var subscription = events.Subscribe<RawChatMessageReceived>(message => published.Add(message));
            var requests = new ChatModerationRequests(catalog, channels, target, authorization,
                Substitute.For<ITwitchHelixClient>(), Substitute.For<ITwitchHelixClient>(), broadcast, accounts, governor,
                factory, events, TimeProvider.System, NullLogger<ChatModerationRequests>.Instance);

            var pollTarget = requests.GetYouTubePollTarget();
            Assert.That(pollTarget?.LiveChatId, Is.EqualTo("live-chat"));
            using var authHandler = new BroadcasterYouTubeAuthHandler(Substitute.For<IPlatformAuthService>(),
                NullLogger<BroadcasterYouTubeAuthHandler>.Instance, accounts) { InnerHandler = handler };
            factory.CreateClient(YouTubeEndpoints.BroadcasterApiHttpClient).Returns(_ =>
                new HttpClient(authHandler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });
            var moderation = new ChatModerationTarget(pollTarget!.Channel, "Канал", "live-chat", "viewer", "message");
            Assert.That(await requests.ApplyAsync(moderation, ChatModerationRequestKind.Ban, CancellationToken.None),
                Is.EqualTo(ChatModerationOutcome.Denied));
            Assert.That(await SubmitAsync(pollTarget), Is.EqualTo(ChatModerationOutcome.Denied));
            Assert.That(handler.Requests, Is.Empty);
            Assert.That(governor.CaptureDiagnostics().CommittedUnits, Is.Zero);
            Assert.That(governor.CaptureDiagnostics().ReservedUnits, Is.Zero);
            factory.CreateClient(YouTubeEndpoints.BroadcasterApiHttpClient).Returns(_ =>
                new HttpClient(handler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });
            var confirmed = await SubmitAsync(pollTarget!);
            Assert.That(confirmed, Is.EqualTo(ChatModerationOutcome.Confirmed));
            if (!start)
            {
                Assert.That(await SubmitAsync(pollTarget!), Is.EqualTo(ChatModerationOutcome.Confirmed));
                Assert.That(governor.CaptureDiagnostics().DuplicateWrites, Is.EqualTo(1));
            }
            var method = start ? "liveChatMessages.insert (poll)" : "liveChatMessages.transition";
            Assert.That(governor.CaptureDiagnostics().Methods![method].Calls, Is.EqualTo(1));
            Assert.That(governor.CaptureDiagnostics().BroadcasterCommittedUnits, Is.EqualTo(20));
            Assert.That(published.Single().Message.ActivePollId, Is.EqualTo(start ? "poll/id" : null));
            Assert.That(published.Single().Message.ChatSessionId, Is.EqualTo("live-chat"));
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

            broadcast.CurrentBroadcast.Returns(current with { LiveChatId = "new-live-chat" });
            Assert.That(await SubmitAsync(pollTarget!), Is.EqualTo(ChatModerationOutcome.Unavailable));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
            Assert.That(published, Has.Count.EqualTo(1));

            Task<ChatModerationOutcome> SubmitAsync(YouTubePollTarget destination) => start
                ? requests.CreateYouTubePollAsync(destination, "Что дальше?", ["А", "Б"], CancellationToken.None)
                : requests.CloseYouTubePollAsync(destination, "poll/id", CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

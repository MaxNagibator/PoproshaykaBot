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
public sealed class YouTubeChatIngestionBatchTests : YouTubeChatIngestionTestFixture
{
    [Test]
    public async Task Pipeline_Integration_Processes_YouTube_Message_And_Messenger_Returns_NotConnected_Without_Broadcast()
    {
        var services = new ServiceCollection();
        services
            .AddCoreInfrastructure(new UiLogSink(), disposeSerilog: false)
            .AddStatistics()
            .AddSettingsStores()
            .AddDebugChannel(DebugChannelOverride.None)
            .AddTwitchClients()
            .AddYouTubeClients()
            .AddGameBoxArt(cacheOnly: true)
            .AddUserAvatars(cacheOnly: true)
            .AddChatPipeline()
            .AddStreamMonitoring()
            .AddBroadcasting()
            .AddPolls()
            .AddHttpServer()
            .AddObsIntegration()
            .AddSelfUpdate()
            .AddDiagnostics();

        services.AddSingleton<BotConnectionManager>();
        services.AddSingleton<IBotConnectionController>(sp => sp.GetRequiredService<BotConnectionManager>());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });

        var bus = provider.GetRequiredService<IEventBus>();
        var pipeline = provider.GetRequiredService<ChatPipelineHandler>();
        var statsHandler = provider.GetRequiredService<StatisticsTrackingHandler>();
        var users = provider.GetRequiredService<UserStatisticsRepository>();
        var platforms = provider.GetRequiredService<IChatPlatformRegistry>();

        var ytPlatform = platforms.GetRequired(StreamingPlatform.YouTube);
        var enqueueResult = ytPlatform.Messenger.Send("test reply");

        var msg = new ChatMessage(
            StreamingPlatform.YouTube,
            ChannelId,
            "yt-pipe-1",
            "UCviewer77",
            "Viewer77",
            "Viewer77",
            "!стрим",
            [("subscriber", "1")],
            [],
            false,
            false,
            false,
            true);

        await bus.PublishAsync(new RawChatMessageReceived(msg, DateTimeOffset.UtcNow), CancellationToken.None);

        var stats = users.ForPlatform(StreamingPlatform.YouTube).GetById("UCviewer77");

        Assert.Multiple(() =>
        {
            Assert.That(pipeline, Is.Not.Null);
            Assert.That(statsHandler, Is.Not.Null);
            Assert.That(ytPlatform.Messenger, Is.InstanceOf<YouTubeMessenger>());
            Assert.That(enqueueResult, Is.EqualTo(ChatEnqueueResult.NotConnected));
            Assert.That(stats, Is.Not.Null);
            Assert.That(stats!.MessageCount, Is.EqualTo(1));
            Assert.That(users.ForPlatform(StreamingPlatform.Twitch).GetById("UCviewer77"), Is.Null);
        });
    }

    [Test]
    public async Task MidBatch_Cancel_And_Monitor_Outage_Preserve_Cursor_Without_Dropping_Or_Replaying()
    {
        var delivered = new List<string>();
        using var cts = new CancellationTokenSource();
        var failSecond = true;

        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(e =>
        {
            if (e.Message.Message == "second" && failSecond)
            {
                failSecond = false;
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            delivered.Add(e.Message.Message);
        });

        var seenTokens = new List<string?>();
        var streamClient = new FakeStreamClient(pageToken =>
        {
            seenTokens.Add(pageToken);
            return
            [
                new YouTubeLiveChatBatch(
                    [
                        TextItem("m-1", _clock.UtcNow.AddSeconds(1), "first"),
                        TextItem("m-2", _clock.UtcNow.AddSeconds(2), "second"),
                    ],
                    "tok-after",
                    TimeSpan.FromSeconds(5),
                    null),
            ];
        });
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        Assert.ThrowsAsync<OperationCanceledException>(() => ingestion.RunSingleIterationAsync(cts.Token));

        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<YouTubeBroadcastSummary>());
        await _streamMonitor.RefreshLiveSnapshotAsync();
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>())
            .Returns([new YouTubeBroadcastSummary("vid-1", ChannelId, "YTBroadcaster", "chat-1", "Live", _clock.UtcNow)]);
        await _streamMonitor.RefreshLiveSnapshotAsync();
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(seenTokens, Is.EqualTo(new string?[] { null, null }));
            Assert.That(delivered, Is.EqualTo(new[] { "first", "second" }));
        });
    }

    [Test]
    public async Task FirstBatchHistoricalItems_PublishRawChatHistoryReceived_WithBatchModeration()
    {
        var historyEvents = new List<RawChatHistoryReceived>();
        var liveEvents = new List<RawChatMessageReceived>();
        using var hSub = _eventBus.Subscribe<RawChatHistoryReceived>(historyEvents.Add);
        using var lSub = _eventBus.Subscribe<RawChatMessageReceived>(liveEvents.Add);

        var deleteItem = new YouTubeLiveChatItem(
            "del-evt-1",
            YouTubeLiveChatItemKind.Tombstone,
            _clock.UtcNow.AddSeconds(-5),
            string.Empty,
            string.Empty,
            new("UCmod", "Mod", false, true, false, false),
            "messageDeletedEvent",
            Moderation: new(YouTubeModerationActionKind.MessageDeleted, TargetMessageId: "hist-deleted"));

        var streamClient = new FakeStreamClient(_ =>
        [
            new YouTubeLiveChatBatch(
                [
                    TextItem("hist-kept", _clock.UtcNow.AddMinutes(-2), "past kept"),
                    TextItem("hist-deleted", _clock.UtcNow.AddMinutes(-1), "past deleted"),
                    deleteItem,
                    TextItem("live-1", _clock.UtcNow.AddSeconds(1), "fresh live"),
                ],
                "tok-1",
                TimeSpan.FromSeconds(5),
                null),
        ]);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(historyEvents, Has.Count.EqualTo(1));
            Assert.That(historyEvents[0].Scope.SessionScopeId, Is.Not.Null.And.Not.Empty);
            Assert.That(historyEvents[0].Messages.Select(static m => m.Message.Id), Is.EqualTo(new[] { "hist-kept", "hist-deleted" }));
            Assert.That(historyEvents[0].Moderations, Has.Count.EqualTo(1));
            Assert.That(historyEvents[0].Moderations![0].TargetMessageId, Is.EqualTo("hist-deleted"));
            Assert.That(liveEvents.Select(static l => l.Message.Id), Is.EqualTo(new[] { "live-1" }));
        }
    }

    [Test]
    public async Task HistoricalBatch_Is_Imported_Once_When_Revoked_Broadcast_Returns()
    {
        var historyEvents = new List<RawChatHistoryReceived>();
        using var subscription = _eventBus.Subscribe<RawChatHistoryReceived>(historyEvents.Add);
        var broadcast = new YouTubeBroadcastSummary("vid-1", ChannelId, "YTBroadcaster", "chat-1", "Live", _clock.UtcNow);
        var source = new MutableBroadcastSource { CurrentBroadcast = broadcast };
        var historicalMessage = TextItem("history-1", _clock.UtcNow.AddMinutes(-1), "past message");
        var batch = new YouTubeLiveChatBatch([historicalMessage], "tok-1", TimeSpan.FromSeconds(5), null);
        var streamClient = new FakeStreamClient(_ => [batch]);
        var pollingClient = new FakePollingClient((_, _) => throw new InvalidOperationException("Unexpected REST polling"));
        var sentMessageTracker = Substitute.For<IYouTubeSentMessageTracker>();
        sentMessageTracker.Contains(historicalMessage.Id, broadcast.LiveChatId).Returns(_ =>
        {
            source.CurrentBroadcast = null;
            return false;
        });

        using var ingestion = CreateIngestion(streamClient, pollingClient, source, sentMessageTracker);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.That(source.CurrentBroadcast, Is.Null);
        Assert.That(historyEvents, Is.Empty);
        sentMessageTracker.Contains(historicalMessage.Id, broadcast.LiveChatId).Returns(false);
        source.CurrentBroadcast = broadcast;

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.That(historyEvents.SelectMany(static e => e.Messages).Select(static m => m.Message.Id),
            Is.EqualTo(new[] { historicalMessage.Id }));
    }
}

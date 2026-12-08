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
public sealed class YouTubeChatIngestionConnectionStatusTests : YouTubeChatIngestionTestFixture
{
    [Test]
    public async Task Broadcast_With_ChatDisabled_Sets_ChatDisabled_Issue_And_Logs_Once()
    {
        var warningEvents = new List<Microsoft.Extensions.Logging.EventId>();
        var capturingLogger = Substitute.For<Microsoft.Extensions.Logging.ILogger<YouTubeChatIngestionService>>();
        capturingLogger.IsEnabled(Arg.Any<Microsoft.Extensions.Logging.LogLevel>()).Returns(true);
        capturingLogger.When(l => l.Log(
                Microsoft.Extensions.Logging.LogLevel.Warning,
                Arg.Any<Microsoft.Extensions.Logging.EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(call => warningEvents.Add(call.ArgAt<Microsoft.Extensions.Logging.EventId>(1)));

        var broadcastSource = new MutableBroadcastSource
        {
            CurrentBroadcast = new("vid-disabled", ChannelId, "YTBroadcaster", string.Empty, "No Chat", _clock.UtcNow)
            {
                IsChatDisabled = true,
            },
        };

        var streamClient = new FakeStreamClient(_ => []);
        var pollingClient = new FakePollingClient((_, _) => Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = new YouTubeChatIngestionService(
            streamClient,
            pollingClient,
            new YouTubeChatMessageMapper(),
            broadcastSource,
            _sessionContext,
            _authService,
            _accountsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            capturingLogger);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        var diag = ingestion.CaptureDiagnostics();

        Assert.Multiple(() =>
        {
            Assert.That(diag.State, Is.EqualTo(ConnectionState.Disconnected));
            Assert.That(diag.Issue, Is.EqualTo(ChatReadIssue.ChatDisabled));
            Assert.That(warningEvents.Count(static id => id.Id == 2112), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task YouTubeChatPlatform_IsEnabled_And_IsConnected_Reflect_Debug_Session_And_Broadcast()
    {
        var targetProvider = Substitute.For<ITargetChannelProvider>();
        targetProvider.Current.Returns(new TargetChannelState(ChannelId, ChannelId, IsDebugSession: true, IsSendingAllowed: false));

        var messenger = Substitute.For<IPlatformMessenger>();
        var platform = new YouTubeChatPlatform(
            _streamMonitor,
            _sessionContext,
            _streamMonitor,
            messenger,
            _settingsStore,
            _accountsStore,
            targetProvider);

        Assert.That(platform.IsEnabled, Is.False);
        Assert.That(platform.IsConnected, Is.True);

        targetProvider.Current.Returns(new TargetChannelState(ChannelId, ChannelId, IsDebugSession: false, IsSendingAllowed: true));
        Assert.That(platform.IsEnabled, Is.True);

        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns([]);
        await _streamMonitor.RefreshLiveSnapshotAsync();
        Assert.That(platform.IsConnected, Is.False);
    }

    [Test]
    public void YouTubeChatPlatform_BotIdentity_Uses_Live_Session_Then_Active_Catalog_Account()
    {
        const string botContext = "backup-bot";
        _accountsStore.UpsertContext(PlatformAuthRole.Bot, botContext, "Резервный бот",
            new() { ChannelId = "UCbackupBot", ChannelTitle = "Резервный бот" });
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_directory, "channels.json"));
        catalog.Save(new()
        {
            Channels = [new() { Platform = StreamingPlatform.YouTube, ChannelId = ChannelId, IsConfigured = true, BotContextId = botContext }],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = ChannelId }],
        });
        var platform = new YouTubeChatPlatform(
            _streamMonitor, _sessionContext, _streamMonitor, Substitute.For<IPlatformMessenger>(),
            _settingsStore, _accountsStore, Substitute.For<ITargetChannelProvider>(), channelCatalogStore: catalog);

        Assert.That(platform.BotIdentity?.DisplayName, Is.EqualTo("YTBot"));
        _sessionContext.Begin(new(ChannelId, ChannelId, "UCbackupBot", "Резервный бот", botContext));
        Assert.That(platform.BotIdentity, Is.EqualTo(new PlatformBotIdentity("UCbackupBot", "Резервный бот")));
        _sessionContext.Clear();
        Assert.That(platform.BotIdentity?.UserId, Is.EqualTo("UCbackupBot"));
    }

    [Test]
    public void YouTubeChatPlatform_ConfiguredChannel_Prefers_Active_Catalog_Entry_Over_Legacy_Settings()
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_directory, "channels-configured.json"));
        var platform = new YouTubeChatPlatform(
            _streamMonitor, _sessionContext, _streamMonitor, Substitute.For<IPlatformMessenger>(),
            _settingsStore, _accountsStore, Substitute.For<ITargetChannelProvider>(), channelCatalogStore: catalog);

        Assert.That(platform.ConfiguredChannel, Is.EqualTo(_settingsStore.Load().Channel.Trim()));

        catalog.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC_CATALOG_1",
                    DisplayName = "Catalog Display",
                    Handle = "@catalogHandle",
                    IsConfigured = true,
                },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_CATALOG_1" }],
        });

        Assert.That(platform.ConfiguredChannel, Is.EqualTo("@catalogHandle"));

        catalog.Mutate(s => s.Channels[0].Handle = string.Empty);
        Assert.That(platform.ConfiguredChannel, Is.EqualTo("Catalog Display"));

        catalog.Mutate(s => s.Channels[0].DisplayName = string.Empty);
        Assert.That(platform.ConfiguredChannel, Is.EqualTo("UC_CATALOG_1"));
    }

    [Test]
    public async Task Cold_Connection_Is_Confirmed_By_The_First_Batch()
    {
        var stream = new ControlledStreamClient(waitForFirstBatch: true);
        var statuses = new List<PlatformChatStatusChanged>();
        using var statusSub = _eventBus.Subscribe<PlatformChatStatusChanged>(statuses.Add);
        using var ingestion = CreateIngestion(stream, Substitute.For<IYouTubeLiveChatPollingClient>());
        var progress = new Progress<string>();
        await ingestion.StartAsync(progress, CancellationToken.None);
        try
        {
            await stream.FirstMoveNextEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(ingestion.IsConnected, Is.False);
                Assert.That(ingestion.CaptureDiagnostics().ConnectedSince, Is.Null);
                Assert.That(statuses.Select(e => e.State), Is.EqualTo(new[] { ConnectionState.Connecting }));
            });

            _clock.UtcNow = _clock.UtcNow.AddSeconds(1);
            await stream.Batches.Writer.WriteAsync(new([], "tok", TimeSpan.FromSeconds(5), null));
            await stream.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(ingestion.IsConnected, Is.True);
                Assert.That(ingestion.CaptureDiagnostics().ConnectedSince, Is.EqualTo(_clock.UtcNow));
                Assert.That(statuses.Select(e => e.State),
                    Is.EqualTo(new[] { ConnectionState.Connecting, ConnectionState.Connected }));
            });
        }
        finally
        {
            await ingestion.StopAsync(progress, CancellationToken.None);
        }
    }

    [Test]
    public async Task CaptureDiagnostics_Reports_PollingInterval_After_First_Batch_And_Null_Before()
    {
        var broadcast = new YouTubeBroadcastSummary("vid-poll", ChannelId, "YTBroadcaster", "chat-poll", "Broadcast Poll", _clock.UtcNow);
        var source = new MutableBroadcastSource { CurrentBroadcast = broadcast };

        var streamClient = new FakeStreamClient(_ =>
            throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "no grpc", "UNIMPLEMENTED"));
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(12), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient, source);

        Assert.That(ingestion.CaptureDiagnostics().PollingInterval, Is.Null);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        var diag = ingestion.CaptureDiagnostics();
        Assert.Multiple(() =>
        {
            Assert.That(diag.Transport, Is.EqualTo(YouTubeChatTransport.RestPolling));
            Assert.That(diag.PollingInterval, Is.EqualTo(TimeSpan.FromSeconds(12)));
        });
    }

    [Test]
    public async Task ChatPlatform_flags_and_ingestion_publishes_PlatformChatStatusChanged()
    {
        var youtubePlatform = new YouTubeChatPlatform(
            _streamMonitor,
            _sessionContext,
            _streamMonitor,
            Substitute.For<IPlatformMessenger>(),
            _settingsStore,
            _accountsStore,
            new FakeTargetChannelProvider(ChannelId));

        Assert.Multiple(() =>
        {
            Assert.That(youtubePlatform.UsesSingleMonitoringRole, Is.False);
            Assert.That(youtubePlatform.UsesChatStatusForBotIndicator, Is.True);
        });

        var events = new List<PlatformChatStatusChanged>();
        using var sub = _eventBus.Subscribe<PlatformChatStatusChanged>(e => events.Add(e));

        var broadcastSource = new MutableBroadcastSource();

        using var service = CreateIngestion(
            new FakeStreamClient(_ => []),
            new FakePollingClient((_, _) => Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null))),
            broadcastSource);

        await service.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(events[^1].State, Is.EqualTo(ConnectionState.Connecting));
            Assert.That(events[^1].Issue, Is.EqualTo(ChatReadIssue.WaitingForActiveBroadcast));
        });

        _authService.BotToken = null;
        broadcastSource.CurrentBroadcast = new YouTubeBroadcastSummary("v1", ChannelId, "Chan", "chat1", "Live", _clock.GetUtcNow());

        await service.RunSingleIterationAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(events[^1].State, Is.EqualTo(ConnectionState.Disconnected));
            Assert.That(events[^1].Issue, Is.EqualTo(ChatReadIssue.MissingBotAuth));
        });

        _authService.BotToken = "bot-token";
        await service.RunSingleIterationAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(events[^1].State, Is.EqualTo(ConnectionState.Connecting));
            Assert.That(events[^1].Issue, Is.EqualTo(ChatReadIssue.None));
        });

        await service.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(events[^1].State, Is.EqualTo(ConnectionState.Disconnected));
            Assert.That(events[^1].Issue, Is.EqualTo(ChatReadIssue.None));
        });
    }

    [Test]
    public async Task PublishChatStatus_Rolls_Back_Published_State_When_EventBus_Fails()
    {
        var shouldFail = true;
        var published = new List<PlatformChatStatusChanged>();
        var failingBus = Substitute.For<IEventBus>();
        failingBus.Subscribe<PlatformAuthorizationRefreshed>(Arg.Any<Func<PlatformAuthorizationRefreshed, CancellationToken, Task>>())
            .Returns(Substitute.For<IDisposable>());
        failingBus.PublishAsync(Arg.Any<PlatformChatStatusChanged>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (shouldFail)
                {
                    return Task.FromException(new InvalidOperationException("bus failure"));
                }

                published.Add(callInfo.ArgAt<PlatformChatStatusChanged>(0));
                return Task.CompletedTask;
            });

        var broadcastSource = new MutableBroadcastSource();
        using var service = new YouTubeChatIngestionService(
            new FakeStreamClient(_ => []),
            new FakePollingClient((_, _) => Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null))),
            new YouTubeChatMessageMapper(),
            broadcastSource,
            _sessionContext,
            _authService,
            _accountsStore,
            _quotaGovernor,
            failingBus,
            _clock,
            NullLogger<YouTubeChatIngestionService>.Instance,
            _settingsStore);

        Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RunSingleIterationAsync(CancellationToken.None));
        Assert.That(published, Is.Empty);

        shouldFail = false;
        await service.RunSingleIterationAsync(CancellationToken.None);

        Assert.That(published, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(published[0].State, Is.EqualTo(ConnectionState.Connecting));
            Assert.That(published[0].Issue, Is.EqualTo(ChatReadIssue.WaitingForActiveBroadcast));
        });
    }
}

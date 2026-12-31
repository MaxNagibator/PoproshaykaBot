using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Chat.Handlers;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Broadcasting;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Moderation;
using PoproshaykaBot.Core.Infrastructure.Events.Polling;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Polls.Handlers;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Tests.Debugging;
using PoproshaykaBot.Core.Tests.Fakes;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.Tests.Chat;

[TestFixture]
public sealed class BroadcastMessengerRoutingTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "poproshayka-broadcast-routing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    [Test]
    public async Task PollAnnouncements_GoOnlyToTwitch_EvenWhenYouTubeConnected()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", isConnected: true);
        var youtube = new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", isConnected: true);
        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch, youtube]), NullLogger<BroadcastMessenger>.Instance);

        var polls = new PollsSettings();
        polls.ChatTemplates.StartEnabled = true;
        polls.ChatTemplates.StartTemplate = "Старт: {title}";
        var pollsStore = Substitute.For<PollsStore>(NullLogger<PollsStore>.Instance, null);
        pollsStore.Load().Returns(polls);

        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        using var handler = new PollChatAnnouncementHandler(messenger, pollsStore, bus, TimeProvider.System);

        var snapshot = new PollSnapshot("p1", null, "Играем?", [new("1", "Да", 0, 0, 0)], DateTime.UtcNow, DateTime.UtcNow.AddMinutes(1), false, 0, PollSnapshotStatus.Active, null);
        await handler.HandleAsync(new PollStarted(snapshot), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(twitch.FakeMessenger.Sent.Select(x => x.Text), Is.EqualTo(new[] { "Старт: Играем?" }));
            Assert.That(youtube.FakeMessenger.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task StreamStatusAndFarewell_SendToConnectedPlatforms_AndPartitionFarewellAudience()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", isConnected: true);
        var youtube = new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", isConnected: true);
        var registry = new ChatPlatformRegistry([twitch, youtube]);
        var messenger = new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance);

        var settings = new AppSettings
        {
            Twitch =
            {
                Channel = "chan",
                AutoBroadcast =
                {
                    AutoBroadcastEnabled = false,
                    StreamStatusNotificationsEnabled = true,
                    StreamStartMessage = "Поехали!",
                },
                Messages =
                {
                    FarewellEnabled = true,
                    Farewell = "Пока, {username}!",
                    DisconnectionEnabled = false,
                },
            },
        };
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        var audience = new AudienceTracker(settingsManager);
        audience.ForPlatform(StreamingPlatform.Twitch).OnUserMessage("t1", "TwitchViewer");
        audience.ForPlatform(StreamingPlatform.YouTube).OnUserMessage("y1", "YouTubeViewer");

        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var broadcastState = Substitute.For<IBroadcastState>();
        var targetsProvider = Substitute.For<IBroadcastPlatformTargetsProvider>();
        targetsProvider.GetTargetPlatforms().Returns(new HashSet<StreamingPlatform> { StreamingPlatform.Twitch, StreamingPlatform.YouTube });

        using var statusHandler = new StreamStatusBroadcastHandler(
            Substitute.For<IBroadcastScheduler>(),
            messenger,
            broadcastState,
            targetsProvider,
            new FakeTargetChannelProvider(),
            settingsManager,
            bus,
            NullLogger<StreamStatusBroadcastHandler>.Instance);
        using var farewellHandler = new FarewellMessageHandler(
            registry,
            audience,
            messenger,
            settingsManager,
            bus,
            NullLogger<FarewellMessageHandler>.Instance);

        await statusHandler.HandleAsync(new PlatformConnectionChanged(StreamingPlatform.Twitch, BotLifecyclePhase.Connected), CancellationToken.None);
        await statusHandler.HandleAsync(new BroadcastStarted(Guid.NewGuid(), StreamingPlatform.Twitch, "chan", null, DateTimeOffset.UtcNow), CancellationToken.None);
        await farewellHandler.HandleAsync(new PlatformConnectionChanged(StreamingPlatform.Twitch, BotLifecyclePhase.Disconnecting), CancellationToken.None);
        await farewellHandler.HandleAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Disconnecting), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(twitch.FakeMessenger.Sent.Select(x => x.Text), Is.EqualTo(new[] { "Поехали!", "Пока, TwitchViewer!" }));
            Assert.That(youtube.FakeMessenger.Sent.Select(x => x.Text), Is.EqualTo(new[] { "Поехали!", "Пока, YouTubeViewer!" }));
        });

        youtube.IsConnected = false;
        messenger.SendToConnected("только подключённым");
        Assert.That(twitch.FakeMessenger.Sent[^1].Text, Is.EqualTo("только подключённым"));
        Assert.That(youtube.FakeMessenger.Sent, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task BroadcastScheduler_UsesTargetsProvider_AndRendersSnapshotPerPlatform()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", isConnected: true);
        twitch.FakeStreamStatus.SetOnline(new() { Title = "Twitch Title", GameName = "Chess", ViewerCount = 100 }, DateTimeOffset.UtcNow);

        var youtube = new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", isConnected: true);
        youtube.FakeStreamStatus.SetOnline(new() { Title = "YouTube Title", GameName = "Coding", ViewerCount = 50 }, DateTimeOffset.UtcNow);

        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch, youtube]), NullLogger<BroadcastMessenger>.Instance);

        var settings = new AppSettings
        {
            Twitch =
            {
                AutoBroadcast =
                {
                    BroadcastMessageTemplate = "{counter}: {title} | {game} | {viewers}",
                },
            },
        };
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        await using var defaultScheduler = new BroadcastScheduler(
            messenger,
            new DefaultBroadcastPlatformTargetsProvider(),
            settingsManager,
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            TimeProvider.System,
            NullLogger<BroadcastScheduler>.Instance);

        defaultScheduler.Start("chan");
        await defaultScheduler.ManualSendAsync();

        Assert.Multiple(() =>
        {
            Assert.That(twitch.FakeMessenger.Sent.Select(x => x.Text), Is.EqualTo(new[] { "1: Twitch Title | Chess | 100" }));
            Assert.That(youtube.FakeMessenger.Sent, Is.Empty);
            Assert.That(defaultScheduler.SentMessagesCount, Is.EqualTo(1));
        });

        twitch.FakeMessenger.Sent.Clear();

        var dualTargets = Substitute.For<IBroadcastPlatformTargetsProvider>();
        dualTargets.GetTargetPlatforms().Returns(new HashSet<StreamingPlatform> { StreamingPlatform.Twitch, StreamingPlatform.YouTube });

        settings.Twitch.AutoBroadcast.Broadcasts[0].OverlayImageId = new string('a', 64);
        await using var dualScheduler = new BroadcastScheduler(
            messenger,
            dualTargets,
            settingsManager,
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            TimeProvider.System,
            NullLogger<BroadcastScheduler>.Instance);

        dualScheduler.Start("chan");
        await dualScheduler.ManualSendAsync();

        Assert.Multiple(() =>
        {
            Assert.That(twitch.FakeMessenger.Sent.Select(x => x.Text), Is.EqualTo(new[] { "1: Twitch Title | Chess | 100" }));
            Assert.That(youtube.FakeMessenger.Sent.Select(x => x.Text), Is.EqualTo(new[] { "1: YouTube Title | Coding | 50" }));
            Assert.That(dualScheduler.SentMessagesCount, Is.EqualTo(1));
            Assert.That(twitch.FakeMessenger.Sent[0].Mark?.Image?.ImageId, Is.EqualTo(settings.Twitch.AutoBroadcast.Broadcasts[0].OverlayImageId));
            Assert.That(youtube.FakeMessenger.Sent[0].Mark?.Image, Is.EqualTo(twitch.FakeMessenger.Sent[0].Mark?.Image));
        });
        await dualScheduler.ManualSendAsync();
        Assert.That(twitch.FakeMessenger.Sent[1].Mark?.Image?.PublicationId, Is.Not.EqualTo(twitch.FakeMessenger.Sent[0].Mark?.Image?.PublicationId));
    }

    [Test]
    public async Task RefreshPreservesOtherDeadlinesAndNumbersAndRearmsAfterEmptySchedule()
    {
        var clock = new Tests.YouTube.Chat.ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch");
        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch]), NullLogger<BroadcastMessenger>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        ScheduledBroadcastMessage first = new() { IntervalMinutes = 2, MessageTemplate = "А{counter}" };
        ScheduledBroadcastMessage second = new() { IntervalMinutes = 3, MessageTemplate = "Б{counter}" };
        settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts = [first, second]);
        await using var scheduler = new BroadcastScheduler(messenger, new DefaultBroadcastPlatformTargetsProvider(), settings,
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance), clock, NullLogger<BroadcastScheduler>.Instance);
        scheduler.Start("chan");
        var secondDeadline = scheduler.GetNextBroadcastTime(second.Id);
        clock.Advance(TimeSpan.FromMinutes(2));
        settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts[0].MessageTemplate = "В{counter}");
        scheduler.RefreshSchedule();
        Assert.That(scheduler.GetNextBroadcastTime(second.Id), Is.EqualTo(secondDeadline));
        clock.Advance(TimeSpan.FromMinutes(1));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(twitch.FakeMessenger.Sent.Select(m => m.Text), Is.EqualTo(new[] { "А1", "Б1", "В2" }));
        settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts.Clear());
        scheduler.RefreshSchedule();
        clock.Advance(TimeSpan.FromHours(1));
        Assert.That(scheduler.NextBroadcastTime, Is.Null);
        Assert.That(scheduler.SentMessagesCount, Is.EqualTo(3));
        settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts.Add(second));
        scheduler.RefreshSchedule();
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.That(twitch.FakeMessenger.Sent[^1].Text, Is.EqualTo("Б1"));
    }

    [Test]
    public async Task LaterBroadcastDoesNotDiscardFirstDeliveryConfirmation()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch");
        var firstDelivery = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        ScheduledBroadcastMessage first = new() { MessageTemplate = "Первое" };
        ScheduledBroadcastMessage second = new() { MessageTemplate = "Второе" };
        settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts = [first, second]);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        await using var scheduler = new BroadcastScheduler(new BroadcastMessenger(new ChatPlatformRegistry([twitch]), NullLogger<BroadcastMessenger>.Instance),
            new DefaultBroadcastPlatformTargetsProvider(), settings, bus, TimeProvider.System, NullLogger<BroadcastScheduler>.Instance);
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = bus.Subscribe<BroadcastSchedulerStateChanged>(_ =>
        {
            if (scheduler.GetLastDispatch(first.Id).GetValueOrDefault(StreamingPlatform.Twitch)?.Delivery?.DeliveryStatus == ChatDeliveryStatus.Sent)
                confirmed.TrySetResult();
        });
        scheduler.Start("chan");
        twitch.FakeMessenger.Delivery = firstDelivery.Task;
        await scheduler.ManualSendAsync(first.Id);
        twitch.FakeMessenger.Delivery = Task.FromResult(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Rejected));
        await scheduler.ManualSendAsync(second.Id);
        firstDelivery.SetResult(new(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1));
        await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(scheduler.GetLastDispatch(second.Id)[StreamingPlatform.Twitch].Delivery?.DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Rejected));
    }

    [Test]
    public async Task OneBrokenTimerDoesNotDelayAnotherOrHideItsError()
    {
        var clock = new Tests.YouTube.Chat.ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch");
        twitch.FakeMessenger.OnQueued = text => { if (text == "Сбой") throw new InvalidOperationException("Ошибка отправки"); };
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts =
            [new() { IntervalMinutes = 1, MessageTemplate = "Сбой" }, new() { IntervalMinutes = 2, MessageTemplate = "ОК" }]);
        await using var scheduler = new BroadcastScheduler(new BroadcastMessenger(new ChatPlatformRegistry([twitch]), NullLogger<BroadcastMessenger>.Instance),
            new DefaultBroadcastPlatformTargetsProvider(), settings, new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance), clock, NullLogger<BroadcastScheduler>.Instance);
        scheduler.Start("chan");
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(scheduler.LastError, Is.EqualTo("Ошибка отправки"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(scheduler.SentMessagesCount, Is.EqualTo(1));
    }

    [Test]
    public async Task BroadcastScheduler_SendsEveryEnabledMessage_WithIndependentOverlayTarget()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", isConnected: true);
        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch]), NullLogger<BroadcastMessenger>.Instance);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var settings = new AppSettings
        {
            Twitch =
            {
                AutoBroadcast =
                {
                    Broadcasts =
                    [
                        new() { Id = firstId, Name = "С оверлеем", MessageTemplate = "Первая {counter}", IntervalMinutes = 5, ShowInOverlay = true },
                        new() { Id = secondId, Name = "Только чат", MessageTemplate = "Вторая {counter}", IntervalMinutes = 17, ShowInOverlay = false },
                        new() { Name = "Выключена", MessageTemplate = "Не отправлять", Enabled = false },
                    ],
                },
            },
        };
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        await using var scheduler = new BroadcastScheduler(
            messenger,
            new DefaultBroadcastPlatformTargetsProvider(),
            settingsManager,
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            TimeProvider.System,
            NullLogger<BroadcastScheduler>.Instance);

        scheduler.Start("chan");
        await scheduler.ManualSendAsync();

        Assert.Multiple(() =>
        {
            Assert.That(twitch.FakeMessenger.Sent.Select(item => item.Text), Is.EqualTo(new[] { "Первая 1", "Вторая 1" }));
            Assert.That(twitch.FakeMessenger.Sent[0].Mark?.Canonical, Is.EqualTo($"broadcast:{firstId:N}"));
            Assert.That(twitch.FakeMessenger.Sent[0].Mark?.Target, Is.EqualTo(CommandResponseTarget.Chat | CommandResponseTarget.Overlay));
            Assert.That(twitch.FakeMessenger.Sent[1].Mark?.Canonical, Is.EqualTo($"broadcast:{secondId:N}"));
            Assert.That(twitch.FakeMessenger.Sent[1].Mark?.Target, Is.EqualTo(CommandResponseTarget.Chat));
            Assert.That(scheduler.SentMessagesCount, Is.EqualTo(2));
            Assert.That(scheduler.Interval, Is.EqualTo(TimeSpan.FromMinutes(5)));
        });
    }

    [Test]
    public async Task BroadcastScheduler_SendsProfileBroadcast_OnlyForSelectedActiveProfile()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", isConnected: true);
        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch]), NullLogger<BroadcastMessenger>.Instance);
        var selectedProfileId = Guid.NewGuid();
        var otherProfileId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var settings = new AppSettings
        {
            Twitch =
            {
                AutoBroadcast =
                {
                    Broadcasts =
                    [
                        new()
                        {
                            Name = "Для выбранного профиля",
                            MessageTemplate = "Профильная рассылка",
                            BroadcastProfileIds = [selectedProfileId, secondId],
                        },
                    ],
                },
            },
        };
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);
        var profilesStore = new BroadcastProfilesStore(
            NullLogger<BroadcastProfilesStore>.Instance,
            Path.Combine(_root, "broadcast-profiles.json"));
        profilesStore.Save(new() { LastAppliedProfileId = otherProfileId, Profiles = [new() { Id = otherProfileId }] });

        await using var scheduler = new BroadcastScheduler(
            messenger,
            new DefaultBroadcastPlatformTargetsProvider(),
            settingsManager,
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            TimeProvider.System,
            NullLogger<BroadcastScheduler>.Instance,
            profilesStore);

        scheduler.Start("chan");
        await scheduler.ManualSendAsync();
        Assert.That(twitch.FakeMessenger.Sent, Is.Empty);

        Assert.That(scheduler.NextBroadcastTime, Is.Null);
        Assert.That(scheduler.EligibleCount, Is.Zero);
        profilesStore.Save(new() { LastAppliedProfileId = selectedProfileId, Profiles = [new() { Id = selectedProfileId }] });
        Assert.That(scheduler.NextBroadcastTime, Is.Not.Null);
        await scheduler.ManualSendAsync();

        profilesStore.Save(new() { LastAppliedProfileId = secondId, Profiles = [new() { Id = secondId }] });
        await scheduler.ManualSendAsync();
        Assert.That(twitch.FakeMessenger.Sent, Has.Count.EqualTo(2));
        profilesStore.Save(new() { LastAppliedProfileId = secondId });
        Assert.That(scheduler.EligibleCount, Is.Zero, "Удалённый профиль не должен подходить по оставшемуся ID");
    }

    [Test]
    public async Task ConnectionGreetingAndModeration_RouteToEventPlatform()
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", isConnected: true);
        var youtube = new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", isConnected: true);
        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch, youtube]), NullLogger<BroadcastMessenger>.Instance);

        var settings = new AppSettings
        {
            Twitch =
            {
                Messages =
                {
                    ConnectionEnabled = true,
                    Connection = "Бот онлайн",
                    RewardEnabled = true,
                    RewardMessage = "+{points} {point_term} для {username}",
                },
            },
        };
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var channel = new ChannelKey(StreamingPlatform.YouTube, "yt-chan");
        var channels = new ChannelCatalogStore(filePath: Path.Combine(_root, "channels.json"));
        channels.Mutate(data => data.Channels.Add(new() { Platform = channel.Platform, ChannelId = channel.ChannelId, IsConfigured = true }));
        var activeBroadcast = Substitute.For<IYouTubeActiveBroadcastSource>();
        activeBroadcast.GetActiveBroadcast(channel).Returns(
            new YouTubeBroadcastSummary("video", channel.ChannelId, "YouTube", "chat", "Live", DateTimeOffset.UnixEpoch));
        var rules = new AutomaticMessageStore(settingsManager, new PollsStore(filePath: Path.Combine(_root, "polls.json")),
            filePath: Path.Combine(_root, "automatic-messages.json"));
        await using var overlay = new SseService(settingsManager, new ObsChatStore(bus, filePath: Path.Combine(_root, "overlay.json")),
            NullLogger<SseService>.Instance, new(), new(), new());
        var dispatcher = new AutomaticMessageDispatcher(rules, new ChatPlatformRegistry([twitch, youtube]), new PlatformChannelRegistry(),
            channels, new DefaultBroadcastPlatformTargetsProvider(), new BroadcastProfilesStore(filePath: Path.Combine(_root, "profiles.json")),
            bus, overlay, TimeProvider.System, NullLogger<AutomaticMessageDispatcher>.Instance, activeBroadcast);
        using var greeting = new AutomaticMessageLifecycle(dispatcher, bus);
        using var moderation = new ModerationChatNotificationHandler(messenger, settingsManager, bus);

        await greeting.HandleAsync(new BotJoinedChannel(StreamingPlatform.YouTube, "yt-chan"), CancellationToken.None);
        await moderation.HandleAsync(new UserRewarded(new(StreamingPlatform.YouTube, "u1"), "Bob", 15, "yt-chan"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(youtube.FakeMessenger.Sent, Has.Count.EqualTo(2));
            Assert.That(youtube.FakeMessenger.Sent[0].Text, Is.EqualTo("Бот онлайн"));
            Assert.That(youtube.FakeMessenger.Sent[1].Text, Does.Contain("Bob").And.Contain("15"));
            Assert.That(twitch.FakeMessenger.Sent, Is.Empty);
        });
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task SwitchingLastLiveChannel_PublishesEndOnlyWhenLeavingCurrentBroadcast(bool nextIsLive, bool youtubeConnected)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var target = new FakeTargetChannelProvider();
        var channels = new PlatformChannelRegistry();
        channels.SetChannel(StreamingPlatform.Twitch, "old-twitch");
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", channels: channels);
        var youtube = new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", isConnected: youtubeConnected);
        var registry = new ChatPlatformRegistry([twitch, youtube]);
        var messenger = new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        settings.Mutate(s =>
        {
            s.Twitch.AutoBroadcast.StreamStartMessage = "Начало";
            s.Twitch.AutoBroadcast.StreamStopMessage = "Окончание";
        });
        using var aggregator = new BroadcastAggregator(
            bus, Substitute.For<IBroadcastDraftCoordinator>(), target, TimeProvider.System, NullLogger<BroadcastAggregator>.Instance);
        using var handler = new StreamStatusBroadcastHandler(
            Substitute.For<IBroadcastScheduler>(), messenger, aggregator, new DefaultBroadcastPlatformTargetsProvider(),
            target, settings, bus, NullLogger<StreamStatusBroadcastHandler>.Instance);

        List<(StreamingPlatform Platform, string? Chat, string Text)> queued = [];
        twitch.FakeMessenger.OnQueued = text => queued.Add((StreamingPlatform.Twitch, channels.GetChannel(StreamingPlatform.Twitch), text));
        youtube.FakeMessenger.OnQueued = text => queued.Add((StreamingPlatform.YouTube, "other-youtube", text));
        await bus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.Twitch, BotLifecyclePhase.Connected));
        if (youtubeConnected)
        {
            await bus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Connected));
        }

        await bus.PublishAsync(new StreamWentOnline(StreamingPlatform.Twitch, "old-twitch", new() { Id = "a" }, ChannelId: "100"));
        Assert.That(queued.Count, Is.EqualTo(youtubeConnected ? 2 : 1));
        queued.Clear();

        var previous = new ChannelKey(StreamingPlatform.Twitch, "100");
        var next = new ChannelCatalogEntry { Platform = StreamingPlatform.Twitch, ChannelId = "200", Handle = "new-twitch" };
        if (nextIsLive)
        {
            await aggregator.ReplaceActiveChannelAsync(StreamingPlatform.Twitch, previous, next, new() { Id = "b" });
        }
        else
        {
            await aggregator.LeaveActiveChannelAsync(StreamingPlatform.Twitch, previous);
        }

        // ChannelSwitchCoordinator sends lifecycle events before storing the new registry binding.
        channels.SetChannel(StreamingPlatform.Twitch, "new-twitch");
        Assert.That(channels.GetChannel(StreamingPlatform.Twitch), Is.EqualTo("new-twitch"));
        Assert.That(aggregator.IsAnyLive, Is.EqualTo(nextIsLive));
        if (nextIsLive)
        {
            Assert.That(queued, Is.Empty);
            return;
        }

        Assert.That(queued, Does.Contain((StreamingPlatform.Twitch, "old-twitch", "Окончание")));
        Assert.That(queued.Count, Is.EqualTo(youtubeConnected ? 2 : 1));
        if (youtubeConnected)
        {
            Assert.That(queued, Does.Contain((StreamingPlatform.YouTube, "other-youtube", "Окончание")));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BroadcastScheduler_KeepsRefusalAlongsideQueuedAndConfirmedDelivery(bool stopTimer)
    {
        var twitch = new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch");
        var youtube = new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", isConnected: false);
        var completion = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        twitch.FakeMessenger.Delivery = completion.Task;
        var messenger = new BroadcastMessenger(new ChatPlatformRegistry([twitch, youtube]), NullLogger<BroadcastMessenger>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var targets = Substitute.For<IBroadcastPlatformTargetsProvider>();
        targets.GetTargetPlatforms().Returns(new HashSet<StreamingPlatform> { StreamingPlatform.Twitch, StreamingPlatform.YouTube });
        await using var scheduler = new BroadcastScheduler(messenger, targets, settings, bus, TimeProvider.System, NullLogger<BroadcastScheduler>.Instance);
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscribe = bus.Subscribe<BroadcastSchedulerStateChanged>(_ =>
        {
            if (scheduler.GetLastDispatch().GetValueOrDefault(StreamingPlatform.Twitch)?.Delivery?.DeliveryStatus == ChatDeliveryStatus.Sent)
            {
                confirmed.TrySetResult();
            }
        });

        scheduler.Start("chan");
        await scheduler.ManualSendAsync();

        var queued = scheduler.GetLastDispatch();
        Assert.Multiple(() =>
        {
            Assert.That(queued[StreamingPlatform.Twitch], Is.EqualTo(new BroadcastPlatformDelivery(ChatEnqueueResult.Queued, true)));
            Assert.That(queued[StreamingPlatform.YouTube].EnqueueResult, Is.EqualTo(ChatEnqueueResult.NotConnected));
            Assert.That(scheduler.QueuedDispatchCount, Is.EqualTo(1));
        });

        if (stopTimer)
        {
            scheduler.Stop();
            Assert.That(scheduler.GetLastDispatch(), Is.EqualTo(queued));
        }

        completion.SetResult(new(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1));
        await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var final = scheduler.GetLastDispatch();
        Assert.Multiple(() =>
        {
            Assert.That(final[StreamingPlatform.Twitch].Delivery?.DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Sent));
            Assert.That(final[StreamingPlatform.Twitch].AwaitingConfirmation, Is.False);
            Assert.That(final[StreamingPlatform.YouTube], Is.EqualTo(queued[StreamingPlatform.YouTube]));
            Assert.That(scheduler.QueuedDispatchCount, Is.EqualTo(stopTimer ? 0 : 1));
        });
    }

    [Test]
    public async Task ModerationChatNotificationHandler_SuppressesNotificationForInactiveChannelOnSamePlatform()
    {
        var ytMessenger = Substitute.For<IPlatformMessenger>();
        var platformB = Substitute.For<IChatPlatform>();
        platformB.Id.Returns(StreamingPlatform.YouTube);
        platformB.IsConnected.Returns(true);
        platformB.ConfiguredChannel.Returns("UC_b");
        platformB.Messenger.Returns(ytMessenger);

        var registry = new ChatPlatformRegistry([platformB]);
        var messenger = new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance);
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "channels.json"));
        catalog.EnsureChannelKnown(new(StreamingPlatform.YouTube, "UC_a"), "Канал A");
        catalog.EnsureChannelKnown(new(StreamingPlatform.YouTube, "UC_b"), "Канал B");

        var settings = new AppSettings
        {
            ChatMessages =
            {
                RewardEnabled = true,
                RewardMessage = "+{points} для {username}",
            },
        };
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        using var moderation = new ModerationChatNotificationHandler(messenger, settingsManager, bus, registry, catalog);

        await moderation.HandleAsync(
            new UserRewarded(new(StreamingPlatform.YouTube, "u1"), "Alice", 15, "UC_a", new(StreamingPlatform.YouTube, "UC_a")),
            CancellationToken.None);
        ytMessenger.DidNotReceive().Send(Arg.Any<string>(), Arg.Any<CommandResponseMark?>(), Arg.Any<ChatSendCategory>(), Arg.Any<ChatOrigin?>());

        await moderation.HandleAsync(
            new UserRewarded(new(StreamingPlatform.YouTube, "u1"), "Alice", 20, "UC_b", new(StreamingPlatform.YouTube, "UC_b")),
            CancellationToken.None);
        ytMessenger.Received(1).Send(Arg.Any<string>(), Arg.Any<CommandResponseMark?>(), ChatSendCategory.EventNotification, Arg.Any<ChatOrigin?>());
    }
}

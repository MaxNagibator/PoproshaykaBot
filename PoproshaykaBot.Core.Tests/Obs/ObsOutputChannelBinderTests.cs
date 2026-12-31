using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Text.Json;

namespace PoproshaykaBot.Core.Tests.Obs;

[TestFixture]
public sealed class ObsOutputChannelBinderTests
{
    private string _tempDir = null!;
    private InMemoryEventBus _eventBus = null!;
    private ObsIntegrationStore _obsStore = null!;
    private ChannelCatalogStore _catalogStore = null!;
    private FakeObsClient _obsClient = null!;

    [TestCase(true, true, "Образование", 1, ChatDeliveryStatus.Sent, AutomaticMessageOutcome.Accepted)]
    [TestCase(true, true, "Образование", 1, ChatDeliveryStatus.ChatUnavailable, AutomaticMessageOutcome.Skipped)]
    [TestCase(true, true, "Образование", 1, ChatDeliveryStatus.Rejected, AutomaticMessageOutcome.Rejected)]
    [TestCase(true, true, "Образование", 1, ChatDeliveryStatus.Unconfirmed, AutomaticMessageOutcome.Unknown)]
    [TestCase(false, true, "Образование", 0, ChatDeliveryStatus.Sent, AutomaticMessageOutcome.Accepted)]
    [TestCase(true, false, "Образование", 0, ChatDeliveryStatus.Sent, AutomaticMessageOutcome.Accepted)]
    [TestCase(true, true, "Другой выход", 0, ChatDeliveryStatus.Sent, AutomaticMessageOutcome.Accepted)]
    public async Task ConfirmedStop_UsesTheBoundEducationChat(
        bool primaryActive, bool sameConnection, string outputName, int expected,
        ChatDeliveryStatus status, AutomaticMessageOutcome expectedOutcome)
        => await CheckStopAsync(primaryActive, sameConnection, outputName, expected, status, expectedOutcome);

    [TestCase(false, "education", "Привяжите выход OBS")]
    [TestCase(true, null, "Чат остановленного эфира недоступен")]
    [TestCase(true, "game", "Чат остановленного эфира недоступен")]
    public async Task MissingSource_ReportsWhyTheInvitationWasSkipped(bool bound, string? broadcastChannel, string detail)
        => await CheckStopAsync(true, true, "Образование", 0, ChatDeliveryStatus.Sent,
            AutomaticMessageOutcome.Skipped, bound, broadcastChannel, detail);

    private async Task CheckStopAsync(
        bool primaryActive, bool sameConnection, string outputName, int expected,
        ChatDeliveryStatus status, AutomaticMessageOutcome expectedOutcome,
        bool bound = true, string? broadcastChannel = "education", string? detail = null)
    {
        var ct = CancellationToken.None;
        var education = new ChannelKey(StreamingPlatform.YouTube, "education");
        var game = new ChannelKey(StreamingPlatform.YouTube, "game");
        _catalogStore.Mutate(settings =>
        {
            settings.Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "twitch", IsConfigured = true, ObsOutputName = "primary" },
                new() { Platform = education.Platform, ChannelId = education.ChannelId, DisplayName = "Образование",
                    IsConfigured = true, ObsOutputName = bound ? "Образование" : string.Empty },
                new() { Platform = game.Platform, ChannelId = game.ChannelId, IsConfigured = true, ObsOutputName = "Игра" },
            ];
            settings.Platforms = [new() { Platform = game.Platform, ActiveChannelId = game.ChannelId }];
        });
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        var app = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings.json"));
        var polls = new PollsStore(filePath: Path.Combine(_tempDir, "polls.json"));
        var rules = new AutomaticMessageStore(app, polls, filePath: Path.Combine(_tempDir, "automatic-messages.json"));
        const string message = "Продолжение: https://youtube.com/@games";
        rules.Mutate(settings => settings.Rules.Add(new()
        {
            Name = "Приглашение",
            Trigger = AutomaticMessageTrigger.ObsOutputStopped,
            ObsOutputName = "Образование",
            Text = message,
            Conditions = new() { RequirePrimaryTwitchOutput = true },
            Destinations = detail is null
                ? [new(AutomaticMessageDestinationKind.SourceChat), new(AutomaticMessageDestinationKind.Channel, education)]
                : [new(AutomaticMessageDestinationKind.SourceChat)],
        }));

        var youtube = Substitute.For<IYouTubeActiveBroadcastSource>();
        if (broadcastChannel is not null)
            youtube.GetActiveBroadcast(education).Returns(
                new YouTubeBroadcastSummary("video-a", broadcastChannel, "Образование", "chat-a", "Live", DateTimeOffset.UnixEpoch));
        var platform = Substitute.For<IChatPlatform>();
        platform.Id.Returns(StreamingPlatform.YouTube);
        platform.IsEnabled.Returns(true);
        var messenger = Substitute.For<IPlatformMessenger>();
        platform.Messenger.Returns(messenger);
        messenger.SendTrackedTo(Arg.Any<ChatOrigin>(), message, ChatSendCategory.EventNotification, Arg.Any<CommandResponseMark>())
            .Returns(new TrackedChatSend(ChatEnqueueResult.Queued, Task.FromResult(
                new ChatAccountSendResult(ChatEnqueueResult.Queued, status))));
        var profiles = new BroadcastProfilesStore(filePath: Path.Combine(_tempDir, "profiles.json"));
        var options = new SseChannelOptions();
        await using var overlay = new SseService(app,
            new ObsChatStore(_eventBus, filePath: Path.Combine(_tempDir, "overlay.json")),
            NullLogger<SseService>.Instance, options, new SseClientRegistry(), new SseDropMetrics());
        var dispatcher = new AutomaticMessageDispatcher(rules, new ChatPlatformRegistry([platform]), new PlatformChannelRegistry(),
            _catalogStore, new DefaultBroadcastPlatformTargetsProvider(), profiles, _eventBus, overlay,
            TimeProvider.System, NullLogger<AutomaticMessageDispatcher>.Instance, youtube);
        var delivered = new TaskCompletionSource<AutomaticMessageDelivered>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = _eventBus.Subscribe<AutomaticMessageDelivered>(outcome => delivered.TrySetResult(outcome));
        using var binder = new ObsOutputChannelBinder(_obsClient, _obsStore, _catalogStore, NullLogger<ObsOutputChannelBinder>.Instance,
            eventBus: _eventBus, automaticMessages: dispatcher, youtube: youtube);
        await _obsClient.ConnectAsync(new("localhost", 4455, string.Empty), ct);
        await binder.StartAsync(ct);

        _obsClient.Raise("StreamStateChanged", JsonSerializer.SerializeToElement(new { outputActive = primaryActive }));
        if (!sameConnection)
        {
            await _obsClient.DisconnectAsync(ct);
            await _obsClient.ConnectAsync(new("localhost", 4455, string.Empty), ct);
        }

        var stopped = JsonSerializer.SerializeToElement(new
        {
            outputName, outputActive = false, outputState = "OBS_WEBSOCKET_OUTPUT_STOPPED",
        });
        _obsClient.Raise("OutputStateChanged", stopped);
        _obsClient.Raise("OutputStateChanged", stopped);
        if (expected > 0 || detail is not null)
        {
            var outcome = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.That((outcome.Channel, outcome.Outcome), Is.EqualTo((bound ? (ChannelKey?)education : null, expectedOutcome)));
            if (detail is not null)
            {
                Assert.That(outcome.Detail, Does.Contain(detail));
                messenger.DidNotReceiveWithAnyArgs().SendTrackedTo(default!, default!, default, default!);
            }
        }

        messenger.Received(expected).SendTrackedTo(Arg.Is<ChatOrigin>(origin => origin.Channel == education && origin.ChatId == "chat-a"),
            message, ChatSendCategory.EventNotification, Arg.Any<CommandResponseMark>());
        messenger.DidNotReceive().SendTrackedTo(Arg.Is<ChatOrigin>(origin => origin.Channel != education),
            Arg.Any<string>(), Arg.Any<ChatSendCategory>(), Arg.Any<CommandResponseMark>());
        await binder.StopAsync(ct);
    }

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"obs-output-binder-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _eventBus = new(NullLogger<InMemoryEventBus>.Instance);
        _obsStore = new(_eventBus, NullLogger<ObsIntegrationStore>.Instance, Path.Combine(_tempDir, "obs.json"));
        _catalogStore = new(NullLogger<ChannelCatalogStore>.Instance, Path.Combine(_tempDir, "channels.json"));
        _obsClient = new();
    }

    [TearDown]
    public async Task TearDownAsync()
    {
        await _obsClient.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [TestCase(ObsOutputNames.PrimaryStreamDisplayName, "Основной выход", true, true)]
    [TestCase("primary", "Основной выход", true, true)]
    [TestCase("primary_stream", "Основной выход", true, true)]
    [TestCase("main", "Основной выход", true, true)]
    [TestCase("adv_stream", "Основной выход", true, true)]
    [TestCase("simple_stream", "Основной выход", true, true)]
    [TestCase("default_stream", "Основной выход", true, true)]
    [TestCase("Основной выход", "YouTube", false, false)]
    [TestCase("YouTube", "Основной выход", true, false)]
    [TestCase("YouTube", "YouTube", false, true)]
    [TestCase("YouTube", "Aitum Stream Suite Output YouTube", false, true)]
    [TestCase("YouTube", "aitum_multi_output_YouTube", false, true)]
    [TestCase("Aitum Stream Suite Output YouTube", "YouTube", false, true)]
    [TestCase("YouTube Gaming", "YouTube", false, false)]
    [TestCase(null, "YouTube", false, false)]
    [TestCase("  ", "YouTube", false, false)]
    public void ObsOutputNames_Matches_HandlesPrimaryAndSecondaryVariants(
        string? boundName,
        string? eventName,
        bool isPrimaryStream,
        bool expected)
    {
        Assert.That(ObsOutputNames.Matches(boundName, eventName, isPrimaryStream), Is.EqualTo(expected));
    }

    [Test]
    public void ChannelCatalogStore_NormalizesAndPersistsObsOutputName()
    {
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC1",
                    DisplayName = "Main",
                    IsConfigured = true,
                    ObsOutputName = "  YouTube Gaming  ",
                },
                new()
                {
                    Platform = StreamingPlatform.Twitch,
                    ChannelId = "123",
                    DisplayName = "TwitchMain",
                    IsConfigured = true,
                    ObsOutputName = "   ",
                },
            ],
        });

        var reloaded = new ChannelCatalogStore(NullLogger<ChannelCatalogStore>.Instance, Path.Combine(_tempDir, "channels.json")).Load();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.Channels.Single(c => c.ChannelId == "UC1").ObsOutputName, Is.EqualTo("YouTube Gaming"));
            Assert.That(reloaded.Channels.Single(c => c.ChannelId == "123").ObsOutputName, Is.Null);
        }
    }

    [Category("YouTubeQuotaBench")]
    [TestCase("primary")]
    [TestCase("aitum-suite")]
    public async Task Active_monitored_youtube_channel_receives_one_start_per_bound_output(string eventKind)
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels = [new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", IsConfigured = true,
                MonitoringEnabled = true, ObsOutputName = eventKind == "primary" ? ObsOutputNames.PrimaryStreamDisplayName : "Game" }],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });
        var youtube = Substitute.For<IYouTubeActiveBroadcastSource>();
        using var binder = new ObsOutputChannelBinder(_obsClient, _obsStore, _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance, youtube: youtube);
        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent(eventKind, "Game");
        RaiseStartEvent(eventKind, "Game");
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);
        youtube.Received(1).OnObsOutputStarted("UC1");
    }

    [TestCase("primary")]
    [TestCase("aitum-suite")]
    [TestCase("aitum-multistream")]
    [TestCase("obs-output-state")]
    public async Task BoundOutputStart_SwitchesActiveChannelAndStartsConnection(string eventKind)
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true },
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC2",
                    DisplayName = "Gaming",
                    IsConfigured = true,
                    ObsOutputName = eventKind == "primary" ? ObsOutputNames.PrimaryStreamDisplayName : "YouTube Gaming",
                },
            ],
            Platforms =
            [
                new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" },
            ],
        });

        var coordinator = Substitute.For<IChannelSwitchCoordinator>();
        coordinator.SwitchActiveChannelAsync(StreamingPlatform.YouTube, new ChannelKey(StreamingPlatform.YouTube, "UC2"), Arg.Any<CancellationToken>())
            .Returns(new ChannelSwitchResult(ChannelSwitchOutcome.Switched, new ChannelKey(StreamingPlatform.YouTube, "UC2")));

        var connection = Substitute.For<IBotConnectionController>();
        connection.GetPhase(StreamingPlatform.YouTube).Returns(BotLifecyclePhase.Idle);

        var ytPlatform = Substitute.For<IChatPlatform>();
        ytPlatform.Id.Returns(StreamingPlatform.YouTube);
        ytPlatform.IsEnabled.Returns(true);
        var registry = Substitute.For<IChatPlatformRegistry>();
        registry.Find(StreamingPlatform.YouTube).Returns(ytPlatform);

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            coordinator,
            connection,
            registry);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent(eventKind, "YouTube Gaming");
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        await coordinator.Received(1).SwitchActiveChannelAsync(
            StreamingPlatform.YouTube,
            new ChannelKey(StreamingPlatform.YouTube, "UC2"),
            Arg.Any<CancellationToken>());
        connection.Received(1).StartConnection(StreamingPlatform.YouTube);
    }

    [Test]
    public async Task UnboundOutputStart_DoesNotSwitchChannelOrConnect()
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube Edu" },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC2", DisplayName = "Gaming", IsConfigured = true },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC2" }],
        });

        var coordinator = Substitute.For<IChannelSwitchCoordinator>();
        var connection = Substitute.For<IBotConnectionController>();

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            coordinator,
            connection);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-suite", "OtherOutput");
        RaiseStartEvent("primary", string.Empty);
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        await coordinator.DidNotReceiveWithAnyArgs().SwitchActiveChannelAsync(default, default, default);
        connection.DidNotReceiveWithAnyArgs().StartConnection(default);
    }

    [TestCase(BotLifecyclePhase.Connected)]
    [TestCase(BotLifecyclePhase.Connecting)]
    [TestCase(BotLifecyclePhase.Disconnecting)]
    public async Task BoundOutputStart_WhenAlreadyActiveAndBusyOrConnected_DoesNotRestartConnection(BotLifecyclePhase phase)
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube Edu" },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var coordinator = Substitute.For<IChannelSwitchCoordinator>();
        var connection = Substitute.For<IBotConnectionController>();
        connection.GetPhase(StreamingPlatform.YouTube).Returns(phase);

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            coordinator,
            connection);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-multistream", "YouTube Edu");
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        await coordinator.DidNotReceiveWithAnyArgs().SwitchActiveChannelAsync(default, default, default);
        connection.DidNotReceiveWithAnyArgs().StartConnection(default);
    }

    [Test]
    public async Task BoundOutputStart_WhenPlatformDisabledOrBlockedByDebug_DoesNotStartConnection()
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC2", DisplayName = "Gaming", IsConfigured = true, ObsOutputName = "YouTube Gaming" },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var coordinator = Substitute.For<IChannelSwitchCoordinator>();
        coordinator.SwitchActiveChannelAsync(StreamingPlatform.YouTube, new ChannelKey(StreamingPlatform.YouTube, "UC2"), Arg.Any<CancellationToken>())
            .Returns(new ChannelSwitchResult(ChannelSwitchOutcome.BlockedByDebugSession, new ChannelKey(StreamingPlatform.YouTube, "UC1")));
        var connection = Substitute.For<IBotConnectionController>();

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            coordinator,
            connection);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-suite", "YouTube Gaming");
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        connection.DidNotReceiveWithAnyArgs().StartConnection(default);
    }

    [Test]
    public async Task BoundOutputStart_WhenStoppedAndStartedAgain_TriggersSecondTime()
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube Edu" },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var connection = Substitute.For<IBotConnectionController>();
        connection.GetPhase(StreamingPlatform.YouTube).Returns(BotLifecyclePhase.Idle);

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            connectionController: connection);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-suite", "YouTube Edu");
        RaiseStartEvent("aitum-suite", "YouTube Edu");
        await binder.WaitPendingAsync();

        _obsClient.Raise("VendorEvent", JsonSerializer.SerializeToElement(new
        {
            vendorName = ObsMultistreamOutputsClient.StreamSuiteVendorName,
            eventType = "stop_output",
            eventData = new { output = "YouTube Edu" },
        }));
        RaiseStartEvent("aitum-suite", "YouTube Edu");
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        connection.Received(2).StartConnection(StreamingPlatform.YouTube);
    }

    [Test]
    public async Task ObsIntegrationService_ListSecondaryOutputNamesAsync_ReturnsEmptyWhenDisconnected()
    {
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        using var integration = new ObsIntegrationService(_obsClient, settingsManager, NullLogger<ObsIntegrationService>.Instance);

        var result = await integration.ListSecondaryOutputNamesAsync(
            new ObsIntegrationSettings { Enabled = true },
            connectIfNeeded: false,
            CancellationToken.None);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public async Task BoundOutputStart_WhenAlreadyActiveAndDebugSessionActive_DoesNotStartConnection()
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube Edu" },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var connection = Substitute.For<IBotConnectionController>();
        connection.GetPhase(StreamingPlatform.YouTube).Returns(BotLifecyclePhase.Idle);

        var targetProvider = Substitute.For<PoproshaykaBot.Core.Debugging.ITargetChannelProvider>();
        targetProvider.DebugPlatform.Returns(StreamingPlatform.YouTube);
        targetProvider.Current.Returns(new PoproshaykaBot.Core.Debugging.TargetChannelState("debug", "debug", true, false));

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            connectionController: connection,
            targetChannelProvider: targetProvider);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-suite", "YouTube Edu");
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        connection.DidNotReceiveWithAnyArgs().StartConnection(default);
    }

    [Test]
    public async Task BoundOutputStart_DuringDisconnecting_StartsConnectionOnceDisconnected()
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube Edu" },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var phase = BotLifecyclePhase.Disconnecting;
        var connection = Substitute.For<IBotConnectionController>();
        connection.GetPhase(StreamingPlatform.YouTube).Returns(_ => phase);

        using var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance,
            connectionController: connection,
            eventBus: _eventBus);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-suite", "YouTube Edu");
        await binder.WaitPendingAsync();
        connection.DidNotReceiveWithAnyArgs().StartConnection(default);

        phase = BotLifecyclePhase.Disconnected;
        await _eventBus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Disconnected));
        await binder.WaitPendingAsync();
        await binder.StopAsync(CancellationToken.None);

        connection.Received(1).StartConnection(StreamingPlatform.YouTube);
    }

    [Test]
    public async Task ProcessOutputStarted_AfterDispose_DoesNotThrowObjectDisposedException()
    {
        _obsStore.Save(new ObsIntegrationSettings { Enabled = true });
        _catalogStore.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube Edu" },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var binder = new ObsOutputChannelBinder(
            _obsClient,
            _obsStore,
            _catalogStore,
            NullLogger<ObsOutputChannelBinder>.Instance);

        await binder.StartAsync(CancellationToken.None);
        RaiseStartEvent("aitum-suite", "YouTube Edu");
        var pending = binder.WaitPendingAsync();
        binder.Dispose();

        Assert.DoesNotThrowAsync(async () => await pending);
    }

    private void RaiseStartEvent(string eventKind, string outputName)
    {
        switch (eventKind)
        {
            case "primary":
                _obsClient.Raise("StreamStateChanged", JsonSerializer.SerializeToElement(new { outputActive = true }));
                break;
            case "aitum-suite":
                _obsClient.Raise("VendorEvent", JsonSerializer.SerializeToElement(new
                {
                    vendorName = ObsMultistreamOutputsClient.StreamSuiteVendorName,
                    eventType = "start_output",
                    eventData = new { output = outputName },
                }));
                break;
            case "aitum-multistream":
                _obsClient.Raise("VendorEvent", JsonSerializer.SerializeToElement(new
                {
                    vendorName = ObsMultistreamOutputsClient.MultistreamVendorName,
                    eventType = "output_started",
                    eventData = new { name = outputName },
                }));
                break;
            case "obs-output-state":
                _obsClient.Raise("OutputStateChanged", JsonSerializer.SerializeToElement(new
                {
                    outputName,
                    outputActive = true,
                }));
                break;
        }
    }

    private sealed class FakeObsClient : IObsWebSocketClient
    {
        public event EventHandler<ObsWebSocketEventArgs>? EventReceived;

        public bool IsConnected { get; private set; }
        public long ConnectionGeneration { get; private set; }

        public DateTimeOffset? LastExchangeAt => null;

        public void Raise(string eventType, JsonElement eventData)
        {
            EventReceived?.Invoke(this, new(eventType, 0, eventData));
        }

        public Task<ObsConnectionSnapshot> ConnectAsync(ObsConnectionOptions options, CancellationToken cancellationToken)
        {
            IsConnected = true;
            ConnectionGeneration++;
            return Task.FromResult(new ObsConnectionSnapshot(true, "31.0.0", "5.5.2", null));
        }

        public Task DisconnectAsync(CancellationToken cancellationToken)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public Task<JsonElement?> SendRequestAsync(string requestType, object? requestData, CancellationToken cancellationToken)
        {
            return Task.FromResult<JsonElement?>(null);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Display;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.IO;
using System.Text.Json;

namespace PoproshaykaBot.Wpf.Tests.Tiles;

[TestFixture]
internal sealed class ChatFallbackAndObsBindingWpfTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pb-wpf-chat-obs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [TestCase(BotLifecyclePhase.Idle, "Коннектор YouTube выключен", "Подключить площадку")]
    [TestCase(BotLifecyclePhase.Disconnected, "Коннектор YouTube выключен", "Подключить площадку")]
    [TestCase(BotLifecyclePhase.Cancelled, "Коннектор YouTube выключен", "Подключить площадку")]
    [TestCase(BotLifecyclePhase.Failed, "Коннектор YouTube выключен", "Подключить площадку")]
    [TestCase(BotLifecyclePhase.Connecting, "Подключение к YouTube…", "Отменить подключение")]
    public void ChatFallback_DistinguishesConnectorDisconnectedFromConnectedWaiting(
        BotLifecyclePhase phase,
        string expectedHeading,
        string expectedActionText)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var connection = new FakeConnectionController(phase);

        using var tile = CreateTile(bus, connection: connection);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.SecondaryChat.HasFallback, Is.True);
            Assert.That(tile.SecondaryChat.FallbackTone, Is.EqualTo(ChatFallbackTone.Disconnected));
            Assert.That(tile.SecondaryChat.IsDisconnectedFallback, Is.True);
            Assert.That(tile.SecondaryChat.FallbackHeading, Is.EqualTo(expectedHeading));
            Assert.That(tile.SecondaryChat.FallbackActionText, Is.EqualTo(expectedActionText));
        }

        tile.SecondaryChat.FallbackActionCommand!.Execute(null);
        if (phase == BotLifecyclePhase.Connecting)
        {
            Assert.That(connection.CancelledPlatforms, Is.EqualTo(new[] { StreamingPlatform.YouTube }));
            Assert.That(connection.StartedPlatforms, Is.Empty);
        }
        else
        {
            Assert.That(connection.StartedPlatforms, Is.EqualTo(new[] { StreamingPlatform.YouTube }));
            Assert.That(connection.CancelledPlatforms, Is.Empty);
        }
    }

    [Test]
    public async Task ChatFallback_RapidLifecycleTransitions_NeverRecreateWebView()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var connection = new FakeConnectionController(BotLifecyclePhase.Idle);

        using var tile = CreateTile(bus, connection: connection);
        var secondaryOpenRequests = 0;
        tile.OpenRequested += (pane, _) =>
        {
            if (ReferenceEquals(pane, tile.SecondaryChat))
            {
                secondaryOpenRequests++;
            }
        };

        connection.Phase = BotLifecyclePhase.Connecting;
        await bus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Connecting));
        connection.Phase = BotLifecyclePhase.Cancelled;
        await bus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Cancelled));
        connection.Phase = BotLifecyclePhase.Connected;
        await bus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Connected));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondaryOpenRequests, Is.Zero);
            Assert.That(tile.SecondaryChat.HasFallback, Is.True);
            Assert.That(tile.SecondaryChat.FallbackTone, Is.EqualTo(ChatFallbackTone.Waiting));
            Assert.That(tile.SecondaryChat.FallbackHeading, Is.EqualTo("Ожидание эфира на EduChannel"));
        }
    }

    [TestCase(false, "Переключить на «GamingChannel»")]
    [TestCase(true, "Переключить канал")]
    public void ChatFallback_WhenConnectedAndMultipleChannelsExist_OffersInPlaceChannelSwitch(
        bool thirdChannelExists,
        string expectedActionText)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(NullLogger<ChannelCatalogStore>.Instance, Path.Combine(_tempDir, "channels.json"));
        var channels = new List<ChannelCatalogEntry>
        {
            new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "EduChannel", IsConfigured = true },
            new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC2", DisplayName = "GamingChannel", IsConfigured = true },
        };
        if (thirdChannelExists)
        {
            channels.Add(new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC3", DisplayName = "BonusChannel", IsConfigured = true });
        }

        catalog.Save(new ChannelsSettings
        {
            Channels = channels,
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        var connection = new FakeConnectionController(BotLifecyclePhase.Connected);
        var switchCoordinator = new FakeSwitchCoordinator();
        var monitor = new FakePlatformChannelMonitor(StreamingPlatform.YouTube);
        monitor.Snapshots[new(StreamingPlatform.YouTube, "UC2")] = new ChannelMonitoringSnapshot(
            new ChannelKey(StreamingPlatform.YouTube, "UC2"),
            "GamingChannel",
            ChannelMonitoringAvailability.Active,
            MonitoringUnavailableReason.None,
            null,
            StreamStatus.Online,
            new StreamInfo { Id = "stream-2", Title = "Playing", GameName = "Games", ViewerCount = 15, StartedAt = DateTime.UtcNow, UserName = "GamingChannel" },
            DateTimeOffset.UtcNow,
            false);
        monitor.Snapshots[new(StreamingPlatform.YouTube, "UC3")] = new ChannelMonitoringSnapshot(
            new ChannelKey(StreamingPlatform.YouTube, "UC3"),
            "BonusChannel",
            ChannelMonitoringAvailability.Active,
            MonitoringUnavailableReason.None,
            null,
            StreamStatus.Offline,
            null,
            DateTimeOffset.UtcNow,
            false);

        using var tile = CreateTile(
            bus,
            catalog: catalog,
            connection: connection,
            switchCoordinator: switchCoordinator,
            monitors: [monitor]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.SecondaryChat.HasSwitchChannelChoices, Is.True);
            Assert.That(tile.SecondaryChat.HasMultipleSwitchChannelChoices, Is.EqualTo(thirdChannelExists));
            Assert.That(tile.SecondaryChat.SelectedSwitchChannel?.ChannelId, Is.EqualTo("UC2"));
            Assert.That(tile.SecondaryChat.SelectedSwitchChannel?.Label, Is.EqualTo("GamingChannel (в эфире)"));
            Assert.That(tile.SecondaryChat.FallbackActionText, Is.EqualTo(expectedActionText));
        }

        tile.SecondaryChat.FallbackActionCommand!.Execute(null);

        Assert.That(switchCoordinator.SwitchedTargets, Is.EqualTo(new[] { new ChannelKey(StreamingPlatform.YouTube, "UC2") }));
    }

    [Test]
    public void ChannelCatalogSettings_LoadsEditsSavesAndClearsObsOutputName()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalogPath = Path.Combine(_tempDir, "channels.json");
        var catalog = new ChannelCatalogStore(NullLogger<ChannelCatalogStore>.Instance, catalogPath);
        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC1",
                    DisplayName = "EduChannel",
                    IsConfigured = true,
                    ObsOutputName = "YouTube Edu",
                },
            ],
        });

        var obsStore = new ObsIntegrationStore(bus, NullLogger<ObsIntegrationStore>.Instance, Path.Combine(_tempDir, "obs.json"));
        var obsSettingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings.json"));
        using var obsClient = new DisconnectedObsClient();
        using var obsIntegration = new ObsIntegrationService(obsClient, obsSettingsManager, NullLogger<ObsIntegrationService>.Instance);

        using var vm = new ChannelCatalogSettingsSectionViewModel(
            catalog,
            obsIntegration: obsIntegration,
            obsIntegrationStore: obsStore);
        var editedCount = 0;
        vm.Edited += (_, _) => editedCount++;
        vm.SelectedPlatform = StreamingPlatform.YouTube;
        vm.Load();

        var item = vm.VisibleChannels.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.ObsOutputName, Is.EqualTo("YouTube Edu"));
            Assert.That(item.HasObsOutput, Is.True);
            Assert.That(vm.AvailableObsOutputs, Does.Contain(ObsOutputNames.PrimaryStreamDisplayName));
            Assert.That(vm.AvailableObsOutputs, Does.Contain("YouTube Edu"));
        }

        item.ObsOutputName = ObsOutputNames.PrimaryStreamDisplayName;
        vm.FlushPendingEdits();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editedCount, Is.EqualTo(1));
            Assert.That(catalog.Load().Channels.Single().ObsOutputName, Is.EqualTo(ObsOutputNames.PrimaryStreamDisplayName));
        }

        item.ClearObsOutputCommand.Execute(null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.HasObsOutput, Is.False);
            Assert.That(catalog.Load().Channels.Single().ObsOutputName, Is.Null);
        }
    }

    [Test]
    public void ChannelCatalogSettings_WarnsWhenTwoChannelsOnSamePlatformShareObsOutput()
    {
        var catalog = new ChannelCatalogStore(NullLogger<ChannelCatalogStore>.Instance, Path.Combine(_tempDir, "channels-dup.json"));
        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "Edu", IsConfigured = true, ObsOutputName = "YouTube" },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC2", DisplayName = "Gaming", IsConfigured = true },
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "TW1", DisplayName = "TwitchMain", IsConfigured = true, ObsOutputName = "YouTube" },
            ],
        });

        var vm = new ChannelCatalogSettingsSectionViewModel(catalog)
        {
            SelectedPlatform = StreamingPlatform.YouTube,
        };
        vm.Load();

        var second = vm.VisibleChannels.Single(c => c.ChannelId == "UC2");
        Assert.That(second.ObsOutputDuplicateWarning, Is.Null);

        second.ObsOutputName = "YouTube";
        Assert.That(second.ObsOutputDuplicateWarning, Does.Contain("Edu"));

        second.ClearObsOutputCommand.Execute(null);
        Assert.That(second.ObsOutputDuplicateWarning, Is.Null);
    }

    [Test]
    public async Task ChatFallback_SetSwitchChannelChoices_PreservesListInstanceWhenChoicesUnchanged()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(NullLogger<ChannelCatalogStore>.Instance, Path.Combine(_tempDir, "channels-choices.json"));
        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC1", DisplayName = "EduChannel", IsConfigured = true },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC2", DisplayName = "GamingChannel", IsConfigured = true },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC1" }],
        });

        using var tile = CreateTile(
            bus,
            catalog: catalog,
            connection: new FakeConnectionController(BotLifecyclePhase.Connected),
            switchCoordinator: new FakeSwitchCoordinator());

        var initialChoices = tile.SecondaryChat.SwitchChannelChoices;
        var initialSelected = tile.SecondaryChat.SelectedSwitchChannel;

        await bus.PublishAsync(new ChannelMonitoringStateChanged(
            StreamingPlatform.YouTube,
            new ChannelKey(StreamingPlatform.YouTube, "UC2"),
            new ChannelMonitoringSnapshot(
                new ChannelKey(StreamingPlatform.YouTube, "UC2"),
                "GamingChannel",
                ChannelMonitoringAvailability.Active,
                MonitoringUnavailableReason.None,
                null,
                StreamStatus.Offline,
                null,
                DateTimeOffset.UtcNow,
                false)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.SecondaryChat.SwitchChannelChoices, Is.SameAs(initialChoices));
            Assert.That(tile.SecondaryChat.SelectedSwitchChannel, Is.SameAs(initialSelected));
        }
    }

    [Test]
    public void ChatFallback_WhenPlatformDisabled_DoesNotShowConnectPlatformButton()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-disabled.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var registry = new ChatPlatformRegistry(
        [
            new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", new FakeStreamStatus(), requiresOnlineStream: false, isEnabled: false),
            new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", new FakeStreamStatus(), requiresOnlineStream: true, configuredChannel: "Edu", isEnabled: false),
        ]);

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new FakeTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new FakeShellLauncher(),
            new FakeDialogService(),
            bus,
            displayStore,
            registry,
            connectionManager: new FakeConnectionController(BotLifecyclePhase.Idle));

        // Имитируем неподключённый чат отключённой площадки без внешнего URL (чтобы не было и fallback-кнопки браузера).
        tile.PrimaryChat.SetSwitchChannelChoices([], null);
        Assert.Multiple(() =>
        {
            Assert.That(tile.SecondaryChat.FallbackActionText, Is.Not.EqualTo("Подключить площадку"));
            Assert.That(tile.SecondaryChat.FallbackHeading, Is.EqualTo("YouTube не подключён"));
        });

        var disabledNoExternal = new FakeChatPlatform(
            StreamingPlatform.Twitch,
            "Twitch",
            new FakeStreamStatus(),
            requiresOnlineStream: false,
            configuredChannel: "streamer",
            isEnabled: false,
            nativeChatUrl: null,
            streamUrl: null);
        var registry2 = new ChatPlatformRegistry([disabledNoExternal]);
        using var tile2 = new ChatDisplayTileViewModel(
            settings,
            new FakeTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new FakeShellLauncher(),
            new FakeDialogService(),
            bus,
            displayStore,
            registry2,
            connectionManager: new FakeConnectionController(BotLifecyclePhase.Idle));

        Assert.Multiple(() =>
        {
            Assert.That(tile2.PrimaryChat.FallbackActionText, Is.Null);
            Assert.That(tile2.PrimaryChat.FallbackActionCommand, Is.Null);
        });
    }

    private ChatDisplayTileViewModel CreateTile(
        IEventBus bus,
        ChannelCatalogStore? catalog = null,
        IBotConnectionController? connection = null,
        IChannelSwitchCoordinator? switchCoordinator = null,
        IEnumerable<IPlatformChannelMonitor>? monitors = null)
    {
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var targetChannel = new FakeTargetChannelProvider();
        var twitchStatus = new FakeStreamStatus();
        var ytStatus = new FakeStreamStatus { CurrentStatus = StreamStatus.Offline };
        var registry = new ChatPlatformRegistry(
        [
            new FakeChatPlatform(StreamingPlatform.Twitch, "Twitch", twitchStatus, requiresOnlineStream: false),
            new FakeChatPlatform(StreamingPlatform.YouTube, "YouTube", ytStatus, requiresOnlineStream: true, configuredChannel: "EduChannel"),
        ]);

        return new ChatDisplayTileViewModel(
            settings,
            targetChannel,
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new FakeShellLauncher(),
            new FakeDialogService(),
            bus,
            displayStore,
            registry,
            channelCatalogStore: catalog,
            connectionManager: connection,
            switchCoordinator: switchCoordinator,
            channelMonitors: monitors);
    }

    private sealed class FakeConnectionController(BotLifecyclePhase phase) : IBotConnectionController
    {
        public BotLifecyclePhase Phase { get; set; } = phase;
        public List<StreamingPlatform> StartedPlatforms { get; } = [];
        public List<StreamingPlatform> CancelledPlatforms { get; } = [];

        public bool IsBusy => Phase is BotLifecyclePhase.Connecting or BotLifecyclePhase.Disconnecting;
        public BotLifecyclePhase CurrentPhase => Phase;
        public bool IsPlatformBusy(StreamingPlatform platform) => Phase is BotLifecyclePhase.Connecting or BotLifecyclePhase.Disconnecting;
        public BotLifecyclePhase GetPhase(StreamingPlatform platform) => Phase;
        public void StartConnection() { }
        public void StartConnection(StreamingPlatform platform) => StartedPlatforms.Add(platform);
        public void CancelConnection() { }
        public void CancelConnection(StreamingPlatform platform) => CancelledPlatforms.Add(platform);
        public Task WaitForConnectionAsync() => Task.CompletedTask;
        public Task WaitForConnectionAsync(StreamingPlatform platform) => Task.CompletedTask;
        public Task StopAsync(BotStopMode mode = BotStopMode.Graceful) => Task.CompletedTask;
        public Task StopAsync(StreamingPlatform platform, BotStopMode mode = BotStopMode.Graceful) => Task.CompletedTask;
    }

    private sealed class FakeSwitchCoordinator : IChannelSwitchCoordinator
    {
        public List<ChannelKey> SwitchedTargets { get; } = [];

        public AutoDiscoverPrompt? GetActivePrompt(StreamingPlatform platform) => null;
        public IReadOnlyList<AutoDiscoverPrompt> GetActivePrompts() => [];

        public Task<ChannelSwitchResult> SwitchActiveChannelAsync(StreamingPlatform platform, ChannelKey targetChannel, CancellationToken cancellationToken = default)
        {
            SwitchedTargets.Add(targetChannel);
            return Task.FromResult(new ChannelSwitchResult(ChannelSwitchOutcome.Switched, targetChannel));
        }

        public Task<ChannelSwitchResult> SwitchActiveChannelAsync(StreamingPlatform platform, ChannelKey targetChannel, bool preservePreselectedNext, CancellationToken cancellationToken = default) =>
            SwitchActiveChannelAsync(platform, targetChannel, cancellationToken);

        public Task<ChannelSwitchResult> SwitchCatalogChannelAsync(ChannelCatalogEntry targetChannel, CancellationToken cancellationToken = default) =>
            SwitchActiveChannelAsync(targetChannel.Platform, targetChannel.Key, cancellationToken);

        public Task<ChannelSwitchResult?> SetPreselectedNextAsync(StreamingPlatform platform, ChannelKey? targetChannel, CancellationToken cancellationToken = default) =>
            Task.FromResult<ChannelSwitchResult?>(null);

        public Task SetSwitchModeAsync(StreamingPlatform platform, ChannelSwitchMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ChannelSwitchResult> ConfirmAutoDiscoverCandidateAsync(StreamingPlatform platform, ChannelKey candidateChannel, CancellationToken cancellationToken = default) =>
            SwitchActiveChannelAsync(platform, candidateChannel, cancellationToken);

        public Task DismissAutoDiscoverPromptAsync(StreamingPlatform platform, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task EvaluateStartupPendingAsync(StreamingPlatform platform, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearActiveChannelAsync(StreamingPlatform platform, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ChannelSwitchResult> RemoveActiveCatalogChannelAsync(ChannelKey channel,
            ChannelCatalogEntry? replacement, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakePlatformChannelMonitor(StreamingPlatform platform) : IPlatformChannelMonitor
    {
        public Dictionary<ChannelKey, ChannelMonitoringSnapshot> Snapshots { get; } = [];
        public StreamingPlatform Platform => platform;
        public string Name => "FakeMonitor";
        public int StartOrder => 0;

        public ChannelMonitoringSnapshot GetSnapshot(ChannelKey channel) =>
            Snapshots.TryGetValue(channel, out var snap)
                ? snap
                : new ChannelMonitoringSnapshot(channel, channel.ChannelId, ChannelMonitoringAvailability.Active, MonitoringUnavailableReason.None, null, StreamStatus.Offline, null, null, false);

        public IReadOnlyList<ChannelMonitoringSnapshot> GetSnapshots() => [.. Snapshots.Values];
        public Task RefreshAsync(ChannelKey? channel = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(IProgress<string>? progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(IProgress<string>? progress, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DisconnectedObsClient : IObsWebSocketClient, IDisposable
    {
        public event EventHandler<ObsWebSocketEventArgs>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected => false;
        public DateTimeOffset? LastExchangeAt => null;
        public Task<ObsConnectionSnapshot> ConnectAsync(ObsConnectionOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(ObsConnectionSnapshot.Disconnected("OBS недоступен"));
        public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<JsonElement?> SendRequestAsync(string requestType, object? requestData, CancellationToken cancellationToken) =>
            Task.FromResult<JsonElement?>(null);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeShellLauncher : IShellLauncher
    {
        public bool Open(string pathOrUrl) => true;
        public bool Reveal(string path) => true;
        public bool Start(string executable, params string[] arguments) => true;
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => false;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => false;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }

    private sealed class FakeTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("streamer", "streamer", false, true);
        public void BeginSession() { }
        public void EndSession() { }
    }

    private sealed class FakeStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus { get; set; } = StreamStatus.Offline;
        public StreamInfo? CurrentStream { get; set; }
        public StreamStatusSnapshot GetSnapshot() => throw new NotSupportedException();
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class FakeChatPlatform(
        StreamingPlatform id,
        string displayName,
        IStreamStatus streamStatus,
        bool requiresOnlineStream,
        string? configuredChannel = "streamer",
        bool isEnabled = true,
        string? nativeChatUrl = "https://example.com/chat",
        string? streamUrl = "https://example.com/stream") : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => isEnabled;
        public bool IsConnected => false;
        public bool UsesChannelCatalog => id == StreamingPlatform.YouTube;
        public bool RequiresOnlineStreamForNativeChat => requiresOnlineStream;
        public string? ConfiguredChannel => configuredChannel;
        public IStreamStatus StreamStatus => streamStatus;
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public string? BuildNativeChatUrl(StreamInfo? stream, string? fallbackChannel, bool darkTheme) =>
            requiresOnlineStream && stream is null ? null : nativeChatUrl;
        public string? BuildStreamUrl(StreamInfo? stream = null) => streamUrl;
    }
}

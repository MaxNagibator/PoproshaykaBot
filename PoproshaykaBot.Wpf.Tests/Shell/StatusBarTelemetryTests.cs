using System.Diagnostics.CodeAnalysis;
using System.IO;
using KeepShell.Bootstrap;
using KeepShell.ViewModels;
using MahApps.Metro.IconPacks;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using PoproshaykaBot.Wpf.Views;

namespace PoproshaykaBot.Wpf.Tests.Shell;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
public sealed class StatusBarTelemetryTests
{
    private static readonly string[] Dictionaries =
    [
        "pack://application:,,,/KeepShell;component/Resources/Themes/Light.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Themes/Tokens.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Converters.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Styles/Controls.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Infrastructure/Converters/AppConverters.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/PlatformIcons.xaml",
    ];

    [OneTimeSetUp]
    public void EnsureApplication()
    {
        TestResources.Ensure(Dictionaries);
    }

    [TestCase(0, null)]
    [TestCase(-5, null)]
    [TestCase(42, "42")]
    [TestCase(999, "999")]
    [TestCase(1000, "1k")]
    [TestCase(3907, "3.9k")]
    [TestCase(9950, "10k")]
    [TestCase(12400, "12k")]
    [TestCase(1250000, "1.3M")]
    public void Формат_микро_бейджа_зрителей_укладывается_в_4_символа(int viewers, string? expected)
    {
        var actual = LiveStreamSummaryCalculator.FormatCompactViewerCount(viewers);
        Assert.That(actual, Is.EqualTo(expected));
        if (actual is not null)
        {
            Assert.That(actual.Length, Is.LessThanOrEqualTo(4));
        }
    }

    [Test]
    public async Task Индикатор_бота_YouTube_отражает_состояние_чата_и_авторизации_а_не_мониторинг()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
        var chatStatus = new ChatConnectionStatus(ConnectionState.Disconnected, null, null, null, ChatReadIssue.None);
        var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube")
        {
            UsesChatStatusForBotIndicator = true,
            ChatStatusProvider = _ => chatStatus,
        };
        var ytAuth = new StubAuthService(StreamingPlatform.YouTube) { HasBotAuth = false };
        var authRegistry = new PlatformAuthRegistry([ytAuth]);
        var connection = new StubConnectionController();

        using var vm = new StreamMonitoringViewModel(
            bus,
            new StubPlatformRegistry(twitch, youtube),
            connection,
            authRegistry);

        var ytGroup = vm.Groups.Single(g => g.Platform == StreamingPlatform.YouTube);
        Assert.Multiple(() =>
        {
            Assert.That(ytGroup.IsVisible, Is.True);
            Assert.That(ytGroup.Bot.Text, Is.EqualTo("Бот: вход"));
            Assert.That(ytGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(ytGroup.Bot.Tooltip, Does.Contain("авторизация"));
        });

        await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Bot, StreamMonitoringStatus.Connected));
        Assert.Multiple(() =>
        {
            Assert.That(ytGroup.Broadcaster.Text, Is.EqualTo("Стример"));
            Assert.That(ytGroup.Broadcaster.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(ytGroup.Bot.Text, Is.EqualTo("Бот: вход"), "Мониторинг стрима не должен подменять статус чата бота");
        });

        ytAuth.HasBotAuth = true;
        chatStatus = new(ConnectionState.Connecting, "UC1", null, null, ChatReadIssue.WaitingForActiveBroadcast);
        await bus.PublishAsync(new PlatformAuthorizationRefreshed(StreamingPlatform.YouTube, PlatformAuthRole.Bot, AuthContextIds.Default));

        Assert.Multiple(() =>
        {
            Assert.That(ytGroup.Bot.Text, Is.EqualTo("Бот: ждёт эфир"));
            Assert.That(ytGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Info));
        });

        chatStatus = new(ConnectionState.Disconnected, "UC1", null, null, ChatReadIssue.QuotaExhausted);
        await bus.PublishAsync(new PlatformChatStatusChanged(StreamingPlatform.YouTube, ConnectionState.Disconnected, ChatReadIssue.QuotaExhausted));

        Assert.Multiple(() =>
        {
            Assert.That(ytGroup.Bot.Text, Is.EqualTo("Бот: квота"));
            Assert.That(ytGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Warning));
        });

        chatStatus = new(ConnectionState.Connected, "UC1", DateTimeOffset.UtcNow, null, ChatReadIssue.None);
        await bus.PublishAsync(new PlatformChatStatusChanged(StreamingPlatform.YouTube, ConnectionState.Connected, ChatReadIssue.None));

        Assert.Multiple(() =>
        {
            Assert.That(ytGroup.Bot.Text, Is.EqualTo("Бот"));
            Assert.That(ytGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Success));
        });

        youtube.IsEnabledValue = false;
        await bus.PublishAsync(new PlatformChatStatusChanged(StreamingPlatform.YouTube, ConnectionState.Disconnected, ChatReadIssue.None));
        await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Bot, StreamMonitoringStatus.Disconnected));

        Assert.That(ytGroup.IsVisible, Is.False);
    }

    [Test]
    public async Task Сводка_зрителей_в_статус_баре_обновляется_независимо_от_плиток_и_не_течёт_после_Dispose()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
        var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube");
        var registry = new StubPlatformRegistry(twitch, youtube);

        using var indicator = new LiveViewersIndicatorViewModel(registry, bus, new ManualUiDispatcher());
        Assert.Multiple(() =>
        {
            Assert.That(indicator.IsVisible, Is.False);
            Assert.That(indicator.ShortText, Is.Empty);
        });

        twitch.MutableStream.Status = StreamStatus.Online;
        twitch.MutableStream.Info = new StreamInfo { Title = "Tw", ViewerCount = 2400 };

        await bus.PublishAsync(new StreamWentOnline(StreamingPlatform.Twitch, "tw", twitch.MutableStream.Info));

        Assert.Multiple(() =>
        {
            Assert.That(indicator.IsVisible, Is.True);
            Assert.That(indicator.OnlineCount, Is.EqualTo(1));
            Assert.That(indicator.TotalViewers, Is.EqualTo(2400));
            Assert.That(indicator.ShortText, Is.EqualTo("2\u00A0400 зр.").Or.EqualTo("2 400 зр."));
        });

        youtube.MutableStream.Status = StreamStatus.Online;
        youtube.MutableStream.Info = new StreamInfo { Title = "Yt", ViewerCount = 1507 };

        await bus.PublishAsync(new StreamWentOnline(StreamingPlatform.YouTube, "yt", youtube.MutableStream.Info));

        Assert.Multiple(() =>
        {
            Assert.That(indicator.IsVisible, Is.True);
            Assert.That(indicator.OnlineCount, Is.EqualTo(2));
            Assert.That(indicator.TotalViewers, Is.EqualTo(3907));
            Assert.That(indicator.ShortText, Is.EqualTo("Всего: 3\u00A0907 зр.").Or.EqualTo("Всего: 3 907 зр."));
            Assert.That(indicator.Tooltip, Does.Contain("Twitch:"));
            Assert.That(indicator.Tooltip, Does.Contain("YouTube:"));
        });

        youtube.MutableStream.Info = new StreamInfo { Title = "Yt", ViewerCount = 1600 };
        await bus.PublishAsync(new ViewerSampleObserved(StreamingPlatform.YouTube, "yt", 1600, DateTimeOffset.UtcNow));
        Assert.That(indicator.TotalViewers, Is.EqualTo(4000));

        indicator.Dispose();
        twitch.MutableStream.Status = StreamStatus.Offline;
        youtube.MutableStream.Status = StreamStatus.Offline;
        await bus.PublishAsync(new StreamWentOffline(StreamingPlatform.Twitch, "tw"));
        Assert.That(indicator.TotalViewers, Is.EqualTo(4000));
    }

    [Test]
    public async Task Мультистрим_заполняет_HeaderStatus_и_StripText_даже_в_свёрнутом_виде()
    {
        var dir = Directory.CreateTempSubdirectory("poproshayka-multistream-header-");
        try
        {
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var catalog = new ChannelCatalogStore(null, Path.Combine(dir.FullName, "channels.json"));
            var connection = new BotConnectionManager(
                new AppHost([], NullLogger<AppHost>.Instance),
                [],
                null,
                bus,
                NullLogger<BotConnectionManager>.Instance);
            var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
            var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube");
            var registry = new StubPlatformRegistry(twitch, youtube);

            using var tile = new MultistreamTileViewModel(
                registry,
                catalog,
                connection,
                new PlatformAuthRegistry([]),
                [],
                bus,
                new ManualUiDispatcher());

            Assert.That(tile.HeaderStatus, Is.Null);

            tile.IsCollapsed = true;
            tile.SetOnScreen(false);
            twitch.MutableStream.Status = StreamStatus.Online;
            twitch.MutableStream.Info = new StreamInfo { Title = "Tw", ViewerCount = 2400 };
            youtube.MutableStream.Status = StreamStatus.Online;
            youtube.MutableStream.Info = new StreamInfo { Title = "Yt", ViewerCount = 1507 };

            await bus.PublishAsync(new ViewerSampleObserved(StreamingPlatform.YouTube, "yt", 1507, DateTimeOffset.UtcNow));

            Assert.That(tile.HeaderStatus, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(tile.HeaderStatus!.Text, Does.StartWith("2 · ").And.EndWith(" зр."));
                Assert.That(tile.HeaderStatus.StripText, Is.EqualTo("3.9k"));
                Assert.That(tile.HeaderStatus.Severity, Is.EqualTo(StatusSeverity.Success));
                Assert.That(tile.HeaderStatus.Description, Does.Contain("Twitch"));
                Assert.That(tile.HeaderStatus.Description, Does.Contain("YouTube"));
            });

            twitch.MutableStream.Status = StreamStatus.Offline;
            youtube.MutableStream.Status = StreamStatus.Offline;
            await bus.PublishAsync(new StreamWentOffline(StreamingPlatform.YouTube, "yt"));

            Assert.That(tile.HeaderStatus, Is.Null);
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }

    [TestCase(940)]
    [TestCase(960)]
    public async Task Пилюли_площадок_и_чип_зрителей_помещаются_в_StatusBarView_при_узком_окне(double width)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
        twitch.MutableStream.Status = StreamStatus.Online;
        twitch.MutableStream.Info = new StreamInfo { Title = "Tw", ViewerCount = 2400 };

        var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube")
        {
            UsesChatStatusForBotIndicator = true,
            ChatStatusProvider = _ => new(ConnectionState.Connected, "UC1", DateTimeOffset.UtcNow, null, ChatReadIssue.None),
        };
        youtube.MutableStream.Status = StreamStatus.Online;
        youtube.MutableStream.Info = new StreamInfo { Title = "Yt", ViewerCount = 1507 };

        var registry = new StubPlatformRegistry(twitch, youtube);
        using var monitoring = new StreamMonitoringViewModel(bus, registry);
        using var liveViewers = new LiveViewersIndicatorViewModel(registry, bus, new ManualUiDispatcher());

        await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.Twitch, PlatformAuthRole.Bot, StreamMonitoringStatus.Connected));
        await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.Twitch, PlatformAuthRole.Broadcaster, StreamMonitoringStatus.Connected));
        await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Broadcaster, StreamMonitoringStatus.Connected));

        var statusBar = new StatusBarView
        {
            DataContext = new
            {
                StreamMonitoring = monitoring,
                LiveViewers = liveViewers,
                StatusSeverity = StatusSeverity.Success,
                StatusText = "Бот подключён",
                IsOverviewSelected = false,
            },
        };

        statusBar.Measure(new(width, 32));
        statusBar.Arrange(new(0, 0, width, 32));
        statusBar.UpdateLayout();

        var viewersChip = FindNamedElement(statusBar, "Сводка зрителей");
        var twitchPill = FindNamedElement(statusBar, "Twitch");
        var youtubePill = FindNamedElement(statusBar, "YouTube");
        var youtubeGroup = monitoring.Groups.Single(static g => g.Platform == StreamingPlatform.YouTube);
        var youtubeBroadcasterIndicator = FindNamedElement(statusBar, youtubeGroup.Broadcaster.Tooltip);

        Assert.Multiple(() =>
        {
            Assert.That(viewersChip, Is.Not.Null);
            Assert.That(viewersChip!.ActualWidth, Is.GreaterThan(40));
            Assert.That(twitchPill, Is.Not.Null);
            Assert.That(twitchPill!.ActualWidth, Is.GreaterThan(60));
            Assert.That(youtubePill, Is.Not.Null);
            Assert.That(youtubePill!.ActualWidth, Is.GreaterThan(60));
            Assert.That(youtubeBroadcasterIndicator, Is.Not.Null);
        });
    }

    [Test]
    public async Task Подсказка_стримера_YouTube_содержит_интервал_опроса_при_активном_UsesChatStatusForBotIndicator()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube")
        {
            UsesChatStatusForBotIndicator = true,
            ChatStatusProvider = _ => new(ConnectionState.Connected, "UC1", DateTimeOffset.UtcNow, null, ChatReadIssue.None),
        };
        var ytMonitor = new StubYouTubeMonitorDiagnostics(new(
            true,
            StreamStatus.Online,
            YouTubeMonitorIssue.None,
            "UC1",
            "vid-1",
            "chat-1",
            1,
            DateTimeOffset.UtcNow,
            0,
            YouTubeMonitoringTransport.InnerTubeDiscovery,
            TimeSpan.FromSeconds(60)));
        var ytChat = new StubYouTubeChatDiagnostics(new(
            ConnectionState.Connected,
            YouTubeChatTransport.InnerTube,
            ChatReadIssue.None,
            "YT",
            "chat-1",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            1,
            0,
            0,
            TimeSpan.FromSeconds(5)));

        using var vm = new StreamMonitoringViewModel(
            bus,
            new StubPlatformRegistry(youtube),
            youtubeMonitorDiagnostics: ytMonitor,
            youtubeChatDiagnostics: ytChat);

        await bus.PublishAsync(new StreamMonitoringStatusChanged(
            StreamingPlatform.YouTube,
            PlatformAuthRole.Bot,
            StreamMonitoringStatus.Connected));

        var ytGroup = vm.Groups.Single(static g => g.Platform == StreamingPlatform.YouTube);
        Assert.That(ytGroup.Broadcaster.Tooltip, Does.Contain("Опрос каждые ~60 с").And.Contain("чат: опрос каждые ~5 с"));
    }

    [Test]
    public void TitleBarView_uses_power_icon_and_explicit_restart_tooltip()
    {
        var titleBar = new TitleBarView();
        var restartButton = (System.Windows.Controls.Button)titleBar.FindName("RestartButton");
        var icon = (PackIconLucide)restartButton.Content;

        Assert.Multiple(() =>
        {
            Assert.That(icon.Kind, Is.EqualTo(PackIconLucideKind.Power));
            Assert.That(restartButton.ToolTip, Is.EqualTo("Перезапустить приложение"));
            Assert.That(System.Windows.Automation.AutomationProperties.GetName(restartButton), Is.EqualTo("Перезапустить приложение"));
        });
    }

    [Test]
    public async Task Индикатор_стримера_YouTube_скрыт_когда_у_активного_канала_не_назначен_стример()
    {
        var dir = Directory.CreateTempSubdirectory("poproshayka-yt-no-streamer-");
        try
        {
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var catalog = new ChannelCatalogStore(null, Path.Combine(dir.FullName, "channels.json"));
            catalog.Mutate(settings =>
            {
                settings.Channels =
                [
                    new()
                    {
                        Platform = StreamingPlatform.YouTube,
                        ChannelId = "UC_BOT_ONLY",
                        DisplayName = "BotOnly",
                        IsConfigured = true,
                        BotAccountId = "UC_BOT",
                        BotVerifiedSubjectId = "UC_BOT",
                        BroadcasterAccountId = null,
                    },
                    new()
                    {
                        Platform = StreamingPlatform.YouTube,
                        ChannelId = "UC_WITH_STREAMER",
                        DisplayName = "WithStreamer",
                        IsConfigured = true,
                        BotAccountId = "UC_BOT",
                        BotVerifiedSubjectId = "UC_BOT",
                        BroadcasterAccountId = "UC_WITH_STREAMER",
                        BroadcasterVerifiedSubjectId = "UC_WITH_STREAMER",
                    },
                ];
                settings.Platforms =
                [
                    new()
                    {
                        Platform = StreamingPlatform.YouTube,
                        ActiveChannelId = "UC_BOT_ONLY",
                    },
                ];
            });

            var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube")
            {
                UsesChatStatusForBotIndicator = true,
                UsesChannelCatalog = true,
                ChatStatusProvider = _ => new(ConnectionState.Connected, "UC_BOT_ONLY", DateTimeOffset.UtcNow, null, ChatReadIssue.None),
            };
            var ytAuth = new StubAuthService(StreamingPlatform.YouTube) { HasBotAuth = true };

            using var vm = new StreamMonitoringViewModel(
                bus,
                new StubPlatformRegistry(youtube),
                new StubConnectionController(),
                new PlatformAuthRegistry([ytAuth]),
                catalogStore: catalog);

            var ytGroup = vm.Groups.Single();

            await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Bot, StreamMonitoringStatus.Connected));
            await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Bot, StreamMonitoringStatus.Disconnected));
            await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Broadcaster, StreamMonitoringStatus.Disconnected));

            Assert.Multiple(() =>
            {
                Assert.That(ytGroup.Bot.IsReported, Is.True);
                Assert.That(ytGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Success));
                Assert.That(ytGroup.Broadcaster.IsReported, Is.False);
            });

            catalog.Mutate(settings => settings.Platforms.Single().ActiveChannelId = "UC_WITH_STREAMER");
            await bus.PublishAsync(new StreamMonitoringStatusChanged(StreamingPlatform.YouTube, PlatformAuthRole.Broadcaster, StreamMonitoringStatus.Connected));

            Assert.Multiple(() =>
            {
                Assert.That(ytGroup.Broadcaster.IsReported, Is.True);
                Assert.That(ytGroup.Broadcaster.Severity, Is.EqualTo(StatusSeverity.Success));
            });

            catalog.Mutate(settings => settings.Platforms.Single().ActiveChannelId = "UC_BOT_ONLY");
            Assert.That(ytGroup.Broadcaster.IsReported, Is.False);
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }

    [Test]
    public async Task Индикатор_стримера_Twitch_не_скрывается_при_ошибке_или_проблеме_доступа_при_активном_боте()
    {
        var dir = Directory.CreateTempSubdirectory("poproshayka-twitch-streamer-warn-");
        try
        {
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var singleRoleTwitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch")
            {
                UsesSingleMonitoringRole = true,
            };

            using var singleRoleVm = new StreamMonitoringViewModel(bus, new StubPlatformRegistry(singleRoleTwitch));
            await bus.PublishAsync(new StreamMonitoringStatusChanged(
                StreamingPlatform.Twitch,
                PlatformAuthRole.Broadcaster,
                StreamMonitoringStatus.Failed,
                "токен отклонён"));
            await bus.PublishAsync(new StreamMonitoringStatusChanged(
                StreamingPlatform.Twitch,
                PlatformAuthRole.Bot,
                StreamMonitoringStatus.Connected));

            var singleGroup = singleRoleVm.Groups.Single();
            Assert.Multiple(() =>
            {
                Assert.That(singleGroup.Bot.IsReported, Is.True);
                Assert.That(singleGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Success));
                Assert.That(singleGroup.Broadcaster.IsReported, Is.True);
                Assert.That(singleGroup.Broadcaster.Severity, Is.EqualTo(StatusSeverity.Error));
            });

            var catalog = new ChannelCatalogStore(null, Path.Combine(dir.FullName, "channels.json"));
            catalog.Mutate(settings =>
            {
                settings.Channels =
                [
                    new()
                    {
                        Platform = StreamingPlatform.Twitch,
                        ChannelId = "100",
                        DisplayName = "thevsakeeper",
                        IsConfigured = true,
                        BotAccountId = "200",
                        BotVerifiedSubjectId = "200",
                        BroadcasterAccountId = "100",
                        BroadcasterVerifiedSubjectId = null,
                    },
                ];
                settings.Platforms =
                [
                    new()
                    {
                        Platform = StreamingPlatform.Twitch,
                        ActiveChannelId = "100",
                    },
                ];
            });

            var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch")
            {
                UsesChannelCatalog = true,
            };
            var twAuth = new StubAuthService(StreamingPlatform.Twitch)
            {
                HasBotAuth = true,
                HasBroadcasterAuth = true,
            };

            using var catalogVm = new StreamMonitoringViewModel(
                bus,
                new StubPlatformRegistry(twitch),
                new StubConnectionController(),
                new PlatformAuthRegistry([twAuth]),
                catalogStore: catalog);

            await bus.PublishAsync(new StreamMonitoringStatusChanged(
                StreamingPlatform.Twitch,
                PlatformAuthRole.Bot,
                StreamMonitoringStatus.Connected));

            var catalogGroup = catalogVm.Groups.Single();
            Assert.Multiple(() =>
            {
                Assert.That(catalogGroup.Bot.IsReported, Is.True);
                Assert.That(catalogGroup.Bot.Severity, Is.EqualTo(StatusSeverity.Success));
                Assert.That(catalogGroup.Broadcaster.IsReported, Is.True);
                Assert.That(catalogGroup.Broadcaster.Severity, Is.EqualTo(StatusSeverity.Warning));
                Assert.That(catalogGroup.Broadcaster.Tooltip, Does.Contain("thevsakeeper"));
            });
        }
        finally
        {
            Directory.Delete(dir.FullName, recursive: true);
        }
    }

    [TestCase(1.0)]
    [TestCase(1.4)]
    public void Микро_бейдж_рейки_помещается_в_38_DIP_при_масштабе_шрифта(double scale)
    {
        var previous = FontScaleManager.Current;
        try
        {
            FontScaleManager.Initialize(scale);
            var stripWidth = DashboardTileViewModel.ScaledCollapsedStripWidth;
            var badge = new System.Windows.Controls.Border
            {
                Padding = new(3, 1, 3, 1),
                BorderThickness = new(1),
                Child = new System.Windows.Controls.TextBlock
                {
                    Text = "3.9k",
                    FontSize = 11 * scale,
                    FontWeight = System.Windows.FontWeights.SemiBold,
                },
            };

            badge.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            Assert.That(badge.DesiredSize.Width, Is.LessThanOrEqualTo(stripWidth));
        }
        finally
        {
            FontScaleManager.Initialize(previous);
        }
    }

    private static System.Windows.FrameworkElement? FindNamedElement(System.Windows.DependencyObject root, string automationName)
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.FrameworkElement fe
                && string.Equals(System.Windows.Automation.AutomationProperties.GetName(fe), automationName, StringComparison.Ordinal))
            {
                return fe;
            }

            if (FindNamedElement(child, automationName) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private sealed class StubConnectionController : IBotConnectionController
    {
        public BotLifecyclePhase CurrentPhase => BotLifecyclePhase.Idle;
        public bool IsBusy => false;
        public BotLifecyclePhase GetPhase(StreamingPlatform platform) => BotLifecyclePhase.Idle;
        public bool IsPlatformBusy(StreamingPlatform platform) => false;
        public void StartConnection() { }
        public void StartConnection(StreamingPlatform platform) { }
        public void CancelConnection() { }
        public void CancelConnection(StreamingPlatform platform) { }
        public Task WaitForConnectionAsync() => Task.CompletedTask;
        public Task WaitForConnectionAsync(StreamingPlatform platform) => Task.CompletedTask;
        public Task StopAsync(BotStopMode mode = BotStopMode.Graceful) => Task.CompletedTask;
        public Task StopAsync(StreamingPlatform platform, BotStopMode mode = BotStopMode.Graceful) => Task.CompletedTask;
    }

    private sealed class StubAuthService(StreamingPlatform platform) : IPlatformAuthService
    {
        public bool HasBotAuth { get; set; }
        public bool HasBroadcasterAuth { get; set; }
        public StreamingPlatform Platform => platform;
        public ValueTask<string?> GetAccessTokenAsync(PlatformAuthRole role, bool forceRefresh = false, CancellationToken ct = default) =>
            new((string?)null);
        public bool HasUsableAccessToken(PlatformAuthRole role) => role == PlatformAuthRole.Bot ? HasBotAuth : HasBroadcasterAuth;
        public bool? HasAuthorizationMaterial(PlatformAuthRole role, string? contextId) => role == PlatformAuthRole.Bot ? HasBotAuth : HasBroadcasterAuth;
        public bool TryClearAccessToken(PlatformAuthRole role, string failedAccessToken) => false;
        public void ResetRetryState(PlatformAuthRole role) { }
    }

    private sealed class StubPlatformRegistry(params IChatPlatform[] platforms) : IChatPlatformRegistry
    {
        public IReadOnlyList<IChatPlatform> All => platforms;
        public bool TryGet(StreamingPlatform platform, [NotNullWhen(true)] out IChatPlatform? chatPlatform)
        {
            chatPlatform = Find(platform);
            return chatPlatform is not null;
        }
        public IChatPlatform? Find(StreamingPlatform platform) => platforms.FirstOrDefault(p => p.Id == platform);
        public IChatPlatform GetRequired(StreamingPlatform platform) => Find(platform) ?? throw new KeyNotFoundException();
        public IReadOnlyList<IChatPlatform> GetEnabled() => platforms.Where(p => p.IsEnabled).ToArray();
        public IReadOnlyList<IChatPlatform> GetConnected() => platforms.Where(p => p.IsConnected).ToArray();
    }

    private sealed class StubPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabledValue { get; set; } = true;
        public bool IsEnabled => IsEnabledValue;
        public bool IsConnected => false;
        public bool UsesSingleMonitoringRole { get; init; }
        public bool UsesChatStatusForBotIndicator { get; init; }
        public bool UsesChannelCatalog { get; init; }
        public Func<BotLifecyclePhase, ChatConnectionStatus?>? ChatStatusProvider { get; init; }
        public MutableStreamStatus MutableStream { get; } = new();
        public IStreamStatus StreamStatus => MutableStream;
        public IPlatformMessenger Messenger => null!;
        public ChatConnectionStatus? CaptureChatStatus(BotLifecyclePhase phase) => ChatStatusProvider?.Invoke(phase);
    }

    private sealed class MutableStreamStatus : IStreamStatus
    {
        public StreamStatus Status { get; set; } = StreamStatus.Offline;
        public StreamInfo? Info { get; set; }
        public StreamStatus CurrentStatus => Status;
        public StreamInfo? CurrentStream => Info;
        public StreamStatusSnapshot GetSnapshot() => new(Status, Info, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubYouTubeMonitorDiagnostics(YouTubeMonitoringStatus status) : IYouTubeMonitorDiagnostics
    {
        public YouTubeMonitoringStatus CaptureDiagnostics() => status;
    }

    private sealed class StubYouTubeChatDiagnostics(YouTubeChatStatus status) : IYouTubeChatDiagnostics
    {
        public YouTubeChatStatus CaptureDiagnostics() => status;
    }
}

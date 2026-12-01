using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using PoproshaykaBot.Wpf.Views;

namespace PoproshaykaBot.Wpf.Tests.Multiplatform;

[TestFixture]
public sealed class MultistreamReadyBannerTests
{
    private static readonly string[] Dictionaries =
    [
        "pack://application:,,,/KeepShell;component/Resources/Themes/Dark.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Themes/Tokens.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Converters.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Styles/Controls.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Infrastructure/Converters/AppConverters.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/PlatformIcons.xaml",
    ];

    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"poproshayka-ready-banner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task Step3_ready_state_shows_single_integrated_green_banner_without_duplicate_bottom_banner()
    {
        TestResources.Ensure(Dictionaries);

        var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
        var registry = new ChatPlatformRegistry([twitch]);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_directory, "channels.json"));
        var accounts = new AccountsStore(filePath: Path.Combine(_directory, "accounts.json"));
        var ytAccounts = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(_directory, "yt-accounts.json"));
        var manager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory, "settings.json"));
        manager.Mutate(s =>
        {
            s.Twitch.ClientId = "tw-client";
            s.Twitch.ClientSecret = "tw-secret";
        });
        accounts.UpsertContext(PlatformAuthRole.Bot, "default", "Bot",
            new() { UserId = "90", Login = "bot", AccessToken = "tok", RefreshToken = "ref" });
        catalog.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.Twitch,
                    ChannelId = "10",
                    DisplayName = "thevsakeeper",
                    IsConfigured = true,
                    BotAccountId = "90",
                    BotContextId = "default",
                    BotVerifiedSubjectId = "90",
                },
            ],
            Platforms = [new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = "10" }],
        });

        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
        var oauth = new OAuthSettingsViewModel(
            DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
            accounts,
            dialogs,
            DispatchProxy.Create<IShellLauncher, InertProxy>(),
            DispatchProxy.Create<IEmbeddedTwitchAuthDialog, InertProxy>(),
            new ManualUiDispatcher(),
            TimeProvider.System,
            NullLoggerFactory.Instance);
        var adapter = new StubChannelAdapter(StreamingPlatform.Twitch);
        var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], accounts, ytAccounts, platformRegistry: registry);
        var groups = new ChannelGroupsSettingsSectionViewModel(catalog, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance));
        var server = new KestrelHttpServer(null!, manager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var settings = new SettingsPageViewModel(
            [
                new TwitchConnectionSettingsContributor(oauth, accounts, manager, NullLogger<TwitchConnectionSettingsContributor>.Instance),
                new ChannelsSettingsSectionContributor(editor, groups, catalog),
            ],
            manager, server, bus, NullLogger<SettingsPageViewModel>.Instance, dialogs, new MemorySettings(),
            platformRegistry: registry);
        await using var connection = new BotConnectionManager(new AppHost([], NullLogger<AppHost>.Instance), [], null, bus, NullLogger<BotConnectionManager>.Instance);
        var dispatcher = new ManualUiDispatcher();
        using var status = new MultistreamTileViewModel(registry, catalog, connection, new PlatformAuthRegistry([]), [], bus, dispatcher);
        var platformAccounts = new PlatformAccountsSectionViewModel(
            catalog, accounts, ytAccounts,
            twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
            settingsManager: manager,
            shellLauncher: DispatchProxy.Create<IShellLauncher, InertProxy>(),
            dialogService: dialogs,
            platformRegistry: registry);
        using var page = new MultistreamPageViewModel(
            settings,
            status,
            [],
            platformAccounts,
            catalogStore: catalog,
            accountsStore: accounts,
            uiDispatcher: dispatcher,
            isHeadlessProvider: static () => true);

        page.OnEnter();
        page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready("Каналы и роли готовы", "Каналов: 1, подтверждено ролей: 1."));

        var view = new MultistreamPageView { DataContext = page };
        view.Measure(new(1100, 720));
        view.Arrange(new(0, 0, 1100, 720));
        view.UpdateLayout();

        var stepCheckBanner = Descendants<FrameworkElement>(view)
            .Single(el => System.Windows.Automation.AutomationProperties.GetAutomationId(el) == "MultistreamStepCheckBanner");
        var bottomReadyBanner = Descendants<FrameworkElement>(view)
            .Single(el => System.Windows.Automation.AutomationProperties.GetAutomationId(el) == "MultistreamReadyBanner");
        var overviewButtons = Descendants<Button>(view)
            .Where(btn => System.Windows.Automation.AutomationProperties.GetAutomationId(btn) == "MultistreamGoToOverview")
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(page.IsPlatformReadyBannerVisible, Is.True);
            Assert.That(page.IsIntegratedReadyActionVisible, Is.True);
            Assert.That(page.IsStandaloneReadyBannerVisible, Is.False);
            Assert.That(stepCheckBanner.Visibility, Is.EqualTo(Visibility.Visible));
            Assert.That(bottomReadyBanner.Visibility, Is.EqualTo(Visibility.Collapsed));
            Assert.That(overviewButtons.Count(btn => IsEffectivelyVisible(btn)), Is.EqualTo(1));
        });

        page.SetStepCheckStateForPreview(MultistreamStepCheckState.Warning("Предупреждение", "Детали"));
        Assert.Multiple(() =>
        {
            Assert.That(page.IsIntegratedReadyActionVisible, Is.False);
            Assert.That(page.IsStandaloneReadyBannerVisible, Is.True);
        });
    }

    private static bool IsEffectivelyVisible(UIElement element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private sealed class StubPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.BackgroundStreamMonitoring | PlatformCapabilities.MultiChannelMonitoring;
        public bool IsEnabled => true;
        public bool IsConnected => false;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public IPlatformMessenger Messenger => null!;
        public string? ConfiguredChannel => null;
        public string? BuildStreamUrl(StreamInfo? currentStream = null) => null;
    }

    private sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Offline;
        public StreamInfo? CurrentStream => null;
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, CurrentStream, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubChannelAdapter(StreamingPlatform platform) : IPlatformChannelAdapter
    {
        public StreamingPlatform Platform => platform;
        public PlatformCapabilities Capabilities => PlatformCapabilities.BackgroundStreamMonitoring | PlatformCapabilities.MultiChannelMonitoring;
        public IReadOnlyList<PlatformAccount>? ListAccounts() => null;
        public Task<ResolvedChannelIdentity?> ResolveChannelIdentityAsync(string rawInput, string? preferredContextId, CancellationToken cancellationToken)
            => Task.FromResult<ResolvedChannelIdentity?>(null);
        public Task<ChannelAccessVerification> VerifyChannelAccessAsync(ChannelKey channel, PlatformAuthRole role, string contextId, CancellationToken cancellationToken)
            => Task.FromResult(new ChannelAccessVerification(true, "90"));
        public Task<ChannelLiveProbeResult> ProbeChannelLiveAsync(ChannelCatalogEntry channel, CancellationToken cancellationToken)
            => Task.FromResult(new ChannelLiveProbeResult(false, true, null));
    }

    public class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }
}

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;

using static PoproshaykaBot.Wpf.Tests.Channels.ChannelCatalogTestSupport;

namespace PoproshaykaBot.Wpf.Tests.Channels;

[TestFixture]
public sealed class ChannelCatalogAddChannelTests : ChannelCatalogProfileTests
{
    [Test]
    public async Task An_unresolved_channel_is_not_added_and_a_default_account_is_not_implicitly_assigned()
    {
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "accounts.json"));
        accounts.Mutate(PlatformAuthRole.Bot, account =>
        {
            account.UserId = "90";
            account.Login = "thebot";
            account.AccessToken = "test-token";
        });
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        catalog.Save(new() { Channels = [new() { Platform = StreamingPlatform.Twitch, ChannelId = "10", IsConfigured = true }] });
        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch, (_, _, _) => new(true, "90"));
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], twitchAccountsStore: accounts,
            uiDispatcher: new ManualUiDispatcher());
        editor.Load();
        editor.NewChannelInput = "https://twitch.tv/unresolved";

        await editor.AddChannelCommand.ExecuteAsync(null);
        var role = editor.VisibleChannels.Single().Roles.Single(value => value.Role == PlatformAuthRole.Bot);
        Assert.Multiple(() =>
        {
            Assert.That(role.SelectedAccount?.IsUnassigned, Is.True);
            Assert.That(role.AccountId, Is.Null);
            Assert.That(role.VerifyCommand.CanExecute(null), Is.False);
            Assert.That(editor.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Error));
        });
        role.SetVerification(new(true, "90"));
        Assert.That(role.AccountId, Is.Null);
        role.SelectedAccount = role.Accounts.Single(option => !option.IsUnassigned);
        Assert.That(role.VerifyCommand.CanExecute(null), Is.True);
        Assert.That(editor.ValidateAssignments(), Is.Not.Null);
    }

    [Test]
    public async Task Registered_platform_resolves_verifies_and_saves_channel_routing()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var target = new ChannelKey(platform, "vk-c");
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        Assert.That(catalog.Save(new()
        {
            Channels =
            [
                new() { Platform = platform, ChannelId = "vk-a", IsConfigured = true },
                new() { Platform = platform, ChannelId = "vk-b", IsConfigured = true },
                new() { Platform = platform, ChannelId = "vk-history", KnownAliases = ["Архивный канал"] },
            ],
            Platforms = [new() { Platform = platform, ActiveChannelId = "vk-a", SwitchMode = ChannelSwitchMode.AutoDiscover }],
        }), Is.True);

        var adapter = new NullResolveAdapter(
            platform,
            (channel, role, context) =>
            {
                Assert.That((channel, role, context), Is.EqualTo((target, PlatformAuthRole.Bot, "vk-bot-grant")));
                return new(true, "vk-bot");
            },
            (raw, context, _) =>
            {
                Assert.That((raw, context), Is.EqualTo(("@vk-c", "vk-bot-grant")));
                return Task.FromResult<ResolvedChannelIdentity?>(new(target, "Третий канал", raw, "https://vkvideo.ru/@vk-c"));
            },
            Accounts:
            [
                new(new(platform, "vk-bot"), "Бот VK",
                    [new("vk-bot-grant", PlatformAuthRole.Bot, "Бот", "vk-bot", "Бот VK", HasToken: true, IsDefault: false)]),
            ]);

        var coordinator = new StubSwitchCoordinator(catalog);
        using var catalogVm = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], switchCoordinator: coordinator,
            uiDispatcher: new ManualUiDispatcher()) { SelectedPlatform = platform };
        var contributor = new ChannelsSettingsSectionContributor(
            catalogVm, new(catalog, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance)), catalog, coordinator);
        var session = new SettingsSessionState { Settings = new() };
        contributor.Load(session);
        using var dirty = contributor.SubscribeDirty(session, static () => { }, static () => { });

        Assert.Multiple(() =>
        {
            Assert.That(catalogVm.SelectedChannel?.ChannelId, Is.EqualTo("vk-a"));
            Assert.That(catalogVm.SelectedSwitchModeOption.Mode, Is.EqualTo(ChannelSwitchMode.AutoDiscover));
            Assert.That(catalogVm.SupportsOwnChannelAuthorization, Is.False);
        });

        catalogVm.NewChannelInput = "@vk-c";
        await catalogVm.AddChannelCommand.ExecuteAsync(null);
        var channel = catalogVm.SelectedChannel!;
        var bot = channel.Roles.Single(role => role.Role == PlatformAuthRole.Bot);
        Assert.Multiple(() =>
        {
            Assert.That(channel.ChannelId, Is.EqualTo(target.ChannelId));
            Assert.That(channel.SupportsMonitoring, Is.True);
            Assert.That(channel.MonitoringEnabled, Is.True);
            Assert.That(bot.CanAuthorize, Is.False);
        });
        bot.SelectedAccount = bot.Accounts.Single(option => !option.IsUnassigned);
        await bot.VerifyCommand.ExecuteAsync(null);
        Assert.That(contributor.ValidateBeforeSave(), Is.Null);
        channel.MonitoringEnabled = false;
        await channel.MakeActiveCommand.ExecuteAsync(null);
        catalogVm.SelectedSwitchModeOption = catalogVm.SwitchModeOptions.Single(option => option.Mode == ChannelSwitchMode.PreselectedNext);
        catalogVm.SelectedPreselectedNextOption = catalogVm.PreselectedNextOptions.Single(option => option.ChannelId == "vk-b");

        catalog.Mutate(settings =>
        {
            settings.Channels.Add(new() { Platform = StreamingPlatform.YouTube, ChannelId = "yt-external", IsConfigured = true });
            settings.Platforms.Add(new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "yt-external" });
        });
        Assert.That(coordinator.Switched, Is.EqualTo(new[] { (platform, target, true) }));

        catalogVm.Load();
        var saved = catalog.FindEntry(target)!;
        Assert.Multiple(() =>
        {
            Assert.That(catalogVm.SelectedChannel?.ChannelId, Is.EqualTo(target.ChannelId));
            Assert.That(catalogVm.SelectedSwitchModeOption.Mode, Is.EqualTo(ChannelSwitchMode.PreselectedNext));
            Assert.That(catalogVm.SelectedPreselectedNextOption.ChannelId, Is.EqualTo("vk-b"));
            Assert.That(saved.MonitoringEnabled, Is.False);
            Assert.That(saved.GetAccountAssignment(PlatformAuthRole.Bot)?.IsVerified, Is.True);
            Assert.That(catalog.FindEntry(new(platform, "vk-history"))?.IsConfigured, Is.False);
            Assert.That(catalog.GetActiveChannel(StreamingPlatform.YouTube)?.ChannelId, Is.EqualTo("yt-external"));
        });
    }

    [Test]
    public async Task ChannelCatalogVm_rejects_unresolved_channel_input_and_preserves_externally_cleared_preselected_next()
    {
        var catalog = new ChannelCatalogStore(null, Path.Combine(Root, "channels2.json"));
        catalog.Mutate(s =>
        {
            s.Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "tw-a", DisplayName = "A", IsConfigured = true },
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "tw-b", DisplayName = "B", IsConfigured = true },
            ];
            s.Platforms =
            [
                new()
                {
                    Platform = StreamingPlatform.Twitch,
                    ActiveChannelId = "tw-a",
                    SwitchMode = ChannelSwitchMode.PreselectedNext,
                    PreselectedNextChannelId = "tw-b",
                },
            ];
        });

        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch);
        using var catalogVm = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter]);
        catalogVm.Load();
        catalogVm.NewChannelInput = "nonexistent_user";
        await catalogVm.AddChannelCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(catalogVm.VisibleChannels, Has.Count.EqualTo(2));
            Assert.That(catalogVm.StatusNotice, Is.Not.Empty);
        });

        var target = catalog.Load();
        target.Platforms[0].PreselectedNextChannelId = null;
        catalogVm.ApplyTo(target);
        Assert.That(target.Platforms[0].PreselectedNextChannelId, Is.Null);
    }

    [Test]
    public async Task AddChannel_on_youtube_logs_failure_and_reports_youtube_error_instead_of_twitch()
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels3.json"));
        var adapter = new NullResolveAdapter(
            StreamingPlatform.YouTube,
            resolve: (_, _, _) => Task.FromException<ResolvedChannelIdentity?>(
                new YouTubeApiException(YouTubeApiErrorKind.Unauthorized, "Токен отсутствует.")));
        var logger = new CapturingLogger<ChannelCatalogSettingsSectionViewModel>();
        using var catalogVm = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], logger: logger);
        catalogVm.Load();
        catalogVm.SelectedPlatform = StreamingPlatform.YouTube;
        catalogVm.NewChannelInput = "https://www.youtube.com/@bob217games";

        await catalogVm.AddChannelCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(catalogVm.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Error));
            Assert.That(catalogVm.StatusNotice, Does.Contain("YouTube").And.Not.Contains("Twitch"));
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
            Assert.That(logger.Warnings[0].Exception, Is.InstanceOf<YouTubeApiException>());
        });
    }

    [Test]
    public async Task AddChannel_on_youtube_with_bot_only_account_passes_bot_context_and_adds_channel()
    {
        var accountsPath = Path.Combine(Root, "yt-accounts.json");
        var ytAccounts = new YouTubeAccountsStore(
            NullLogger<YouTubeAccountsStore>.Instance,
            accountsPath);
        ytAccounts.UpsertContext(
            PlatformAuthRole.Bot,
            "yt-bot-only",
            "YouTube Bot",
            new()
            {
                ChannelId = "UC_BOT",
                ChannelTitle = "YouTube Bot",
                AccessToken = "bot-token",
            });

        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "yt-channels.json"));
        string? capturedContext = null;
        var resolvedKey = new ChannelKey(StreamingPlatform.YouTube, "UC_FOREIGN");
        var adapter = new NullResolveAdapter(
            StreamingPlatform.YouTube,
            resolve: (raw, preferredContext, _) =>
            {
                capturedContext = preferredContext;
                return Task.FromResult<ResolvedChannelIdentity?>(new(
                    resolvedKey,
                    raw,
                    raw,
                    "https://youtube.com/@foreign"));
            });

        using var catalogVm = new ChannelCatalogSettingsSectionViewModel(
            catalog,
            [adapter],
            youtubeAccountsStore: ytAccounts);
        catalogVm.Load();
        catalogVm.SelectedPlatform = StreamingPlatform.YouTube;
        catalogVm.NewChannelInput = "@foreign";

        await catalogVm.AddChannelCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(capturedContext, Is.EqualTo("yt-bot-only"));
            Assert.That(catalogVm.VisibleChannels, Has.Count.EqualTo(1));
            Assert.That(catalogVm.VisibleChannels[0].ChannelId, Is.EqualTo("UC_FOREIGN"));
        });
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add((logLevel, exception, formatter(state, exception)));
            }
        }
    }
}

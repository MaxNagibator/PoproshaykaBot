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
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;

using static PoproshaykaBot.Wpf.Tests.Channels.ChannelCatalogTestSupport;

namespace PoproshaykaBot.Wpf.Tests.Channels;

[TestFixture]
public sealed class ChannelCatalogAccountTests : ChannelCatalogProfileTests
{
    [Test]
    public async Task Signing_in_from_a_channel_role_saves_the_grant_and_verifies_that_assignment()
    {
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "accounts.json"));
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(Root, "settings.json"));
        settings.Mutate(s =>
        {
            s.Twitch.ClientId = "test-client";
            s.Twitch.ClientSecret = "test-secret";
        });
        var channel = new ChannelKey(StreamingPlatform.Twitch, "10");
        catalog.Save(new() { Channels = [new() { Platform = channel.Platform, ChannelId = channel.ChannelId, IsConfigured = true }] });
        var auth = new TestEmbeddedAuth();
        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch, (key, role, context) =>
        {
            Assert.That((key, role, context), Is.EqualTo((channel, PlatformAuthRole.Bot, "tw-bot-90")));
            return new(true, "90");
        });

        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], twitchAccountsStore: accounts,
            twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(), settingsManager: settings,
            shellLauncher: new NoOpLauncher(), embeddedTwitchAuth: auth);
        editor.Load();
        var bot = editor.VisibleChannels.Single().Roles.Single(role => role.Role == PlatformAuthRole.Bot);
        await bot.AuthorizeCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(bot.AccountId, Is.EqualTo("90"));
            Assert.That(bot.Status, Is.EqualTo("Доступ подтверждён"));
            Assert.That(editor.ValidateAssignments(), Is.Null);
            Assert.That(accounts.ListAccounts().Single().Key.AccountId, Is.EqualTo("90"));
            Assert.That(editor.VisibleChannels.Single().ToEntry().GetAccountAssignment(PlatformAuthRole.Broadcaster), Is.Null);
        });
    }

    [Test]
    public async Task Empty_catalog_authorizes_a_default_bot_for_channel_lookup_without_adding_the_bot_as_a_channel()
    {
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "accounts.json"));
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(Root, "settings.json"));
        settings.Mutate(current =>
        {
            current.Twitch.ClientId = "test-client";
            current.Twitch.ClientSecret = "test-secret";
        });
        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch, resolve: (raw, context, _) =>
        {
            Assert.That(context, Is.EqualTo(AuthContextIds.Default));
            return Task.FromResult<ResolvedChannelIdentity?>(new(new(StreamingPlatform.Twitch, "10"), raw, raw, "https://twitch.tv/streamer"));
        });
        using var vm = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], twitchAccountsStore: accounts,
            twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(), settingsManager: settings,
            shellLauncher: new NoOpLauncher(), embeddedTwitchAuth: new TestEmbeddedAuth());
        vm.Load();

        Assert.That(vm.AuthorizeDefaultBotCommand.CanExecute(null), Is.True);
        await vm.AuthorizeDefaultBotCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(vm.HasChannels, Is.False);
            Assert.That(vm.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(accounts.Load(PlatformAuthRole.Bot).UserId, Is.EqualTo("90"));
        });

        vm.NewChannelInput = "streamer";
        await vm.AddChannelCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(vm.SelectedChannel?.ChannelId, Is.EqualTo("10"));
            Assert.That(vm.SelectedChannel?.ToEntry().GetAccountAssignment(PlatformAuthRole.Bot)?.Account.AccountId, Is.EqualTo("90"));
            Assert.That(vm.AuthorizeDefaultBotCommand.CanExecute(null), Is.False);
        });
    }

    [Test]
    public async Task One_account_can_be_verified_for_two_channels_and_survives_reloading_the_profile()
    {
        var accountsPath = Path.Combine(Root, "accounts.json");
        var channelsPath = Path.Combine(Root, "channels.json");
        var accounts = new AccountsStore(filePath: accountsPath);
        accounts.UpsertContext(PlatformAuthRole.Bot, "shared-bot", "Бот", new() { UserId = "90", Login = "shared", AccessToken = "test-bot" });
        accounts.UpsertContext(PlatformAuthRole.Broadcaster, "same-user", "Стример", new() { UserId = "90", Login = "shared", AccessToken = "test-owner" });

        var catalog = new ChannelCatalogStore(filePath: channelsPath);
        catalog.Save(new()
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "10", DisplayName = "Канал A", IsConfigured = true, BotContextId = "shared-bot", BotVerifiedSubjectId = "90" },
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "20", DisplayName = "Канал B", IsConfigured = true },
            ],
        });
        var secondKey = new ChannelKey(StreamingPlatform.Twitch, "20");
        var subject = new Queue<string>(["other-id", "90"]);
        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch, (key, role, context) =>
        {
            Assert.That((key, role, context), Is.EqualTo((secondKey, PlatformAuthRole.Bot, "shared-bot")));
            return new(true, subject.Dequeue());
        });

        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], twitchAccountsStore: accounts,
            uiDispatcher: new ManualUiDispatcher());
        editor.Load();
        var platformAccount = accounts.ListAccounts().Single();
        var firstRole = editor.VisibleChannels.Single(c => c.ChannelId == "10").Roles.Single(role => role.Role == PlatformAuthRole.Bot);
        var secondRole = editor.VisibleChannels.Single(c => c.ChannelId == "20").Roles.Single(role => role.Role == PlatformAuthRole.Bot);
        secondRole.SelectedAccount = secondRole.Accounts.Single(option => !option.IsUnassigned);
        await secondRole.VerifyCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(platformAccount.Key, Is.EqualTo(new PlatformAccountKey(StreamingPlatform.Twitch, "90")));
            Assert.That(platformAccount.Authorizations, Has.Count.EqualTo(2));
            Assert.That(firstRole.SelectedAccount?.AccountId, Is.EqualTo("90"));
            Assert.That(firstRole.Status, Is.EqualTo("Доступ подтверждён"));
            Assert.That(secondRole.Status, Does.Contain("не подтвердила"));
            Assert.That(editor.ValidateAssignments(), Does.Contain("Канал B"));
        });

        await secondRole.VerifyCommand.ExecuteAsync(null);
        Assert.That(editor.ValidateAssignments(), Is.Null);
        var settings = catalog.Load();
        editor.ApplyTo(settings);
        Assert.That(catalog.Save(settings), Is.True);

        var reopened = new ChannelCatalogStore(filePath: channelsPath);
        var bindings = reopened.Load().Channels.Select(channel => channel.GetAccountAssignment(PlatformAuthRole.Bot)).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(bindings.Select(binding => binding?.Account), Is.EqualTo(new[] { platformAccount.Key, platformAccount.Key }));
            Assert.That(bindings.Select(binding => binding?.IsVerified), Is.All.True);
            Assert.That(new AccountsStore(filePath: accountsPath).Load(PlatformAuthRole.Bot, "shared-bot").AccessToken, Is.EqualTo("test-bot"));
        });
    }

    [Test]
    public void Supported_empty_account_list_shows_warning_and_existing_roles_do_not_block_unrelated_edits()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "empty-accounts.json"));
        catalog.Mutate(settings => settings.Channels =
        [
            new() { Platform = StreamingPlatform.Twitch, ChannelId = "local", IsConfigured = true },
            new() { Platform = platform, ChannelId = "external", IsConfigured = true, BotAccountId = "missing", BotVerifiedSubjectId = "missing" },
            new() { Platform = platform, ChannelId = "empty", IsConfigured = true },
        ]);
        using var vm = new ChannelCatalogSettingsSectionViewModel(catalog, [new NullResolveAdapter(platform, Accounts: [])],
            platformRegistry: new StubPlatformRegistry(new StubPlatform(platform, "Площадка из реестра", "external")));
        vm.Load();
        vm.SelectedChannel!.DisplayName = "Локальное имя";
        Assert.That(vm.ValidateAssignments(), Is.Null);

        vm.SelectedPlatform = platform;
        var role = vm.VisibleChannels.Single(channel => channel.ChannelId == "empty").Roles.Single(role => role.Role == PlatformAuthRole.Bot);
        Assert.Multiple(() =>
        {
            Assert.That(role.CanManageAccount, Is.True);
            Assert.That(role.StatusSeverity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(vm.ValidateAssignments(), Is.Null);
        });
        role.Assign("candidate", "vk-bot");
        Assert.That(vm.ValidateAssignments(), Does.Contain("Площадка из реестра"));
    }

    [Test]
    public async Task Streamer_only_account_appears_in_bot_dropdown_and_can_be_upgraded_or_cleared()
    {
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "accounts-cross.json"));
        accounts.UpsertContext(PlatformAuthRole.Broadcaster, "tw-broadcaster-90", "streamer90",
            new() { UserId = "90", Login = "streamer90", AccessToken = "tok-broadcaster", RefreshToken = "ref-broadcaster" });
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-cross.json"));
        catalog.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.Twitch,
                    ChannelId = "10",
                    DisplayName = "Канал 10",
                    IsConfigured = true,
                    BroadcasterAccountId = "90",
                    BroadcasterContextId = "tw-broadcaster-90",
                    BroadcasterVerifiedSubjectId = "90",
                },
            ],
        });
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(Root, "settings-cross.json"));
        settings.Mutate(s =>
        {
            s.Twitch.ClientId = "test-client";
            s.Twitch.ClientSecret = "test-secret";
        });
        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch, (key, role, context) => new(true, "90"));
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], twitchAccountsStore: accounts,
            twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(), settingsManager: settings,
            shellLauncher: new NoOpLauncher(), embeddedTwitchAuth: new TestEmbeddedAuth());
        editor.Load();

        var channel = editor.VisibleChannels.Single();
        var bot = channel.Roles.Single(r => r.Role == PlatformAuthRole.Bot);
        var broadcaster = channel.Roles.Single(r => r.Role == PlatformAuthRole.Broadcaster);

        var crossOption = bot.Accounts.Single(option => option.AccountId == "90");
        Assert.Multiple(() =>
        {
            Assert.That(crossOption.HasRoleGrant, Is.False);
            Assert.That(crossOption.DisplayName, Does.Contain("streamer90").And.Contain("нужны права бота"));
            Assert.That(broadcaster.ClearAssignmentCommand.CanExecute(null), Is.True);
        });

        bot.SelectedAccount = crossOption;
        Assert.Multiple(() =>
        {
            Assert.That(bot.NeedsRoleGrant, Is.True);
            Assert.That(bot.AuthorizationLabel, Is.EqualTo("Выдать права бота"));
            Assert.That(bot.VerifyCommand.CanExecute(null), Is.False);
            Assert.That(editor.ValidateAssignments(), Does.Contain("Выдайте права роли"));
        });

        await bot.AuthorizeCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(bot.NeedsRoleGrant, Is.False);
            Assert.That(bot.Status, Is.EqualTo("Доступ подтверждён"));
            Assert.That(editor.ValidateAssignments(), Is.Null);
        });

        broadcaster.ClearAssignmentCommand.Execute(null);
        Assert.Multiple(() =>
        {
            Assert.That(broadcaster.AccountId, Is.Null);
            Assert.That(broadcaster.HasAssignedAccount, Is.False);
            Assert.That(broadcaster.SelectedAccount?.IsUnassigned, Is.True);
            Assert.That(editor.ValidateAssignments(), Is.Null);
        });

        bot.SelectedAccount = bot.Accounts.Single(option => option.IsUnassigned);
        Assert.Multiple(() =>
        {
            Assert.That(bot.AccountId, Is.Null);
            Assert.That(bot.HasAssignedAccount, Is.False);
        });

        var saved = catalog.Load();
        editor.ApplyTo(saved);
        Assert.Multiple(() =>
        {
            Assert.That(saved.Channels.Single().GetAccountAssignment(PlatformAuthRole.Broadcaster), Is.Null);
            Assert.That(saved.Channels.Single().GetAccountAssignment(PlatformAuthRole.Bot), Is.Null);
        });
    }

    [Test]
    public async Task Selecting_unverified_or_ungranted_role_warns_and_does_not_persist_to_catalog_until_verified()
    {
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "accounts-f5.json"));
        accounts.UpsertContext(PlatformAuthRole.Broadcaster, "tw-bc-90", "streamer90",
            new() { UserId = "90", Login = "streamer90", AccessToken = "tok-bc", RefreshToken = "ref-bc" });
        accounts.UpsertContext(PlatformAuthRole.Bot, "tw-bot-91", "bot91",
            new() { UserId = "91", Login = "bot91", AccessToken = "tok-bot", RefreshToken = "ref-bot" });

        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-f5.json"));
        catalog.Save(new()
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "10", DisplayName = "Канал 10", IsConfigured = true },
            ],
        });

        var adapter = new NullResolveAdapter(StreamingPlatform.Twitch, (_, _, _) => new(true, "91"));
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], twitchAccountsStore: accounts,
            uiDispatcher: new ManualUiDispatcher());
        var contributor = new ChannelsSettingsSectionContributor(
            editor, new(catalog, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance)), catalog);
        var session = new SettingsSessionState { Settings = new() };
        contributor.Load(session);
        using var dirty = contributor.SubscribeDirty(session, static () => { }, static () => { });

        var bot = editor.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Bot);

        // Выбор аккаунта без прав роли: предупреждение и запрет записи в channels.json.
        bot.SelectedAccount = bot.Accounts.Single(option => option.AccountId == "90");
        Assert.Multiple(() =>
        {
            Assert.That(editor.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(editor.StatusNotice, Does.Contain("Выдайте права роли"));
            Assert.That(contributor.ValidateBeforeSave(), Does.Contain("Выдайте права роли"));
            Assert.That(catalog.Load().Channels.Single().BotAccountId, Is.Null);
        });

        // Выбор аккаунта с правами роли, но без проверки доступа: тоже не пишется на диск.
        bot.SelectedAccount = bot.Accounts.Single(option => option.AccountId == "91");
        Assert.Multiple(() =>
        {
            Assert.That(editor.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(editor.StatusNotice, Does.Contain("Проверьте доступ"));
            Assert.That(contributor.ValidateBeforeSave(), Does.Contain("Проверьте доступ"));
            Assert.That(catalog.Load().Channels.Single().BotAccountId, Is.Null);
        });

        // После успешной проверки доступа назначение сохраняется и предупреждение снимается.
        await bot.VerifyCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(contributor.ValidateBeforeSave(), Is.Null);
            Assert.That(editor.StatusNotice, Is.Null);
            var persisted = catalog.Load().Channels.Single();
            Assert.That(persisted.BotAccountId, Is.EqualTo("91"));
            Assert.That(persisted.BotVerifiedSubjectId, Is.EqualTo("91"));
        });
    }

    [Test]
    public void ValidateAssignments_is_scoped_to_selected_platform_and_switching_clears_foreign_warning()
    {
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "accounts-scope.json"));
        accounts.UpsertContext(PlatformAuthRole.Broadcaster, "tw-bc-90", "streamer90",
            new() { UserId = "90", Login = "streamer90", AccessToken = "tok-bc", RefreshToken = "ref-bc" });
        var ytAccounts = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(Root, "yt-scope.json"));
        ytAccounts.UpsertContext(PlatformAuthRole.Bot, "yt-bot", "YT Bot",
            new() { ChannelId = "UC_BOT", ChannelTitle = "YT Bot", AccessToken = "tok-yt" });

        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-scope.json"));
        catalog.Save(new()
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "10", DisplayName = "thevsakeeper", IsConfigured = true },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_MAIN", DisplayName = "@bob217", IsConfigured = true, BotAccountId = "UC_BOT", BotVerifiedSubjectId = "UC_BOT" },
            ],
        });

        var twitchAdapter = new NullResolveAdapter(StreamingPlatform.Twitch);
        var youtubeAdapter = new NullResolveAdapter(StreamingPlatform.YouTube);
        using var editor = new ChannelCatalogSettingsSectionViewModel(
            catalog, [twitchAdapter, youtubeAdapter], twitchAccountsStore: accounts, youtubeAccountsStore: ytAccounts,
            uiDispatcher: new ManualUiDispatcher());
        editor.Load();

        var broadcaster = editor.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Broadcaster);
        broadcaster.SelectedAccount = broadcaster.Accounts.Single(o => o.AccountId == "90");

        Assert.Multiple(() =>
        {
            Assert.That(editor.ValidateAssignments(), Does.Contain("thevsakeeper").And.Contain("Twitch"));
            Assert.That(editor.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(editor.StatusNotice, Does.Contain("Twitch"));
        });

        editor.SelectedPlatform = StreamingPlatform.YouTube;

        Assert.Multiple(() =>
        {
            Assert.That(editor.ValidateAssignments(), Is.Null);
            Assert.That(editor.StatusNotice, Is.Null);
        });

        editor.SelectedPlatform = StreamingPlatform.Twitch;

        Assert.Multiple(() =>
        {
            Assert.That(editor.ValidateAssignments(), Does.Contain("thevsakeeper"));
            Assert.That(editor.StatusNoticeSeverity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(editor.StatusNotice, Does.Contain("thevsakeeper"));
        });
    }

    [Test]
    public async Task CheckPlatformChannelsAsync_youtube_ready_details_is_concise_without_trailing_fragment()
    {
        var ytAccounts = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(Root, "yt-ready.json"));
        ytAccounts.UpsertContext(PlatformAuthRole.Bot, "default", "YT Bot",
            new() { ChannelId = "UC_BOT", ChannelTitle = "YT Bot", AccessToken = "tok-yt" });
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-ready.json"));
        catalog.Save(new()
        {
            Channels = [new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_MAIN", DisplayName = "@bob217", IsConfigured = true, BotAccountId = "UC_BOT", BotContextId = "default", BotVerifiedSubjectId = "UC_BOT" }],
        });

        var adapter = new NullResolveAdapter(StreamingPlatform.YouTube);
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter], youtubeAccountsStore: ytAccounts);
        editor.SelectedPlatform = StreamingPlatform.YouTube;
        editor.Load();

        var state = await editor.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.Kind, Is.EqualTo(MultistreamStepCheckKind.Ready));
            Assert.That(state.Details, Is.Not.Null);
            Assert.That(state.Details, Does.Not.Contain("для полной проверки."));
        });
    }

    [TestCase("current")]
    [TestCase("switch")]
    [TestCase("switch-back")]
    [TestCase("reload")]
    public async Task Own_channel_sign_in_reports_only_to_its_original_view(string transition)
    {
        const string message = "Вход прерван.";
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        var login = new DelayedAccountLogin();
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, accountLogins: [login]);
        editor.Load();

        var authorization = editor.AuthorizeOwnChannelCommand.ExecuteAsync(null);
        if (transition is "switch" or "switch-back")
        {
            editor.SelectedPlatform = StreamingPlatform.YouTube;
        }

        if (transition == "switch-back")
        {
            editor.SelectedPlatform = StreamingPlatform.Twitch;
        }

        if (transition == "reload")
        {
            editor.Load();
        }

        login.Result.SetResult(new(message, StatusSeverity.Warning, []));
        await authorization;

        Assert.That(editor.StatusNotice, Is.EqualTo(transition == "current" ? message : null));
    }

    private sealed class DelayedAccountLogin : IPlatformAccountLogin
    {
        public StreamingPlatform Platform => StreamingPlatform.Twitch;
        public bool CanAuthorize => true;
        public bool SupportsEmbeddedBrowser => false;
        public TaskCompletionSource<PlatformAccountLoginResult> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PlatformAccountLoginResult> AuthorizeAsync(PlatformAccountLoginRequest request,
            CancellationToken cancellationToken = default) => Result.Task;
    }

    private sealed class TestEmbeddedAuth : IEmbeddedTwitchAuthDialog
    {
        public Task<EmbeddedTwitchAuthResult> AuthorizeAsync(EmbeddedTwitchAuthRequest request, CancellationToken cancellationToken = default)
        {
            Assert.That((request.Role, request.CheckBroadcasterChannel), Is.EqualTo((PlatformAuthRole.Bot, false)));
            var flow = new OAuthFlowResult("fake-token", "fake-refresh", request.Scopes, "somebot", "90", 3600);
            return Task.FromResult(EmbeddedTwitchAuthResult.Completed(flow));
        }
    }

    public class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException(targetMethod?.Name);
    }
}

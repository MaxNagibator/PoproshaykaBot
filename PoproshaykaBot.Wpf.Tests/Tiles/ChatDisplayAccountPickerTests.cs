using KeepShell.Bootstrap;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Display;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.IO;

namespace PoproshaykaBot.Wpf.Tests.Tiles;

[TestFixture]
internal sealed class ChatDisplayAccountPickerTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pb-chat-picker-" + Guid.NewGuid().ToString("N"));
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

    [Test]
    public async Task TwitchAccountLogin_EmbeddedLinksProfile_AndCancelOrSystemLoginPreservesExistingSession()
    {
        var accountsPath = Path.Combine(_tempDir, "accounts.json");
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings.json"));
        settings.Mutate(s =>
        {
            s.Twitch.ClientId = "cid";
            s.Twitch.ClientSecret = "csec";
            s.Twitch.RedirectUri = "http://localhost:8080/callback";
        });

        var store = new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath);
        var oauth = new StubTwitchOAuthService();
        var embeddedProfile = Guid.NewGuid().ToString("N");
        var embedded = new StubEmbeddedTwitchAuthDialog();
        var login = new TwitchAccountLogin(
            settings,
            store,
            oauth,
            new StubShellLauncher(),
            TimeProvider.System,
            embeddedTwitchAuth: embedded);

        embedded.NextResult = EmbeddedTwitchAuthResult.Completed(
            new OAuthFlowResult("acc-1", "ref-1", [.. TwitchScopes.BotRequired], "alice", "101", 3600)
            {
                BrowserProfileName = embeddedProfile,
            });

        var firstResult = await login.AuthorizeAsync(new(
            [PlatformAuthRole.Bot],
            AccountId: null,
            ContextId: null,
            Scopes: [],
            UseSystemBrowser: false));

        var afterEmbedded = new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath).ListAccounts();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResult.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(afterEmbedded, Has.Count.EqualTo(1));
            Assert.That(afterEmbedded[0].Authorizations[0].ChatBrowserProfile?.ProfileName, Is.EqualTo(embeddedProfile));
        }

        embedded.NextResult = EmbeddedTwitchAuthResult.Canceled("Авторизация отменена");
        var cancelResult = await login.AuthorizeAsync(new(
            [PlatformAuthRole.Bot],
            AccountId: "101",
            ContextId: AuthContextIds.Default,
            Scopes: [],
            UseSystemBrowser: false));

        oauth.NextSystemFlow = new OAuthFlowResult("acc-2", "ref-2", [.. TwitchScopes.BotRequired], "alice", "101", 3600);
        var systemResult = await login.AuthorizeAsync(new(
            [PlatformAuthRole.Bot],
            AccountId: "101",
            ContextId: AuthContextIds.Default,
            Scopes: [],
            UseSystemBrowser: true));

        var reloaded = new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelResult.ChangedAuthorizations, Is.Empty);
            Assert.That(systemResult.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(reloaded.Load(PlatformAuthRole.Bot).AccessToken, Is.EqualTo("acc-2"));
            Assert.That(reloaded.Load(PlatformAuthRole.Bot).BrowserProfileName, Is.EqualTo(embeddedProfile));
        }
    }

    [Test]
    public async Task YouTubeAccountLogin_EmbeddedLinksProfile_AndCancelOrSystemLoginPreservesExistingSession()
    {
        var ytSettingsPath = Path.Combine(_tempDir, "yt-settings.json");
        var ytAccountsPath = Path.Combine(_tempDir, "youtube-accounts.json");
        var ytSettings = new YouTubeSettingsStore(NullLogger<YouTubeSettingsStore>.Instance, ytSettingsPath);
        ytSettings.Save(new() { Enabled = true, ClientId = "yt-cid" });
        var ytStore = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, ytAccountsPath);
        ytStore.SaveClientSecret("yt-secret");

        var oauth = new StubYouTubeOAuthService();
        var embeddedProfile = Guid.NewGuid().ToString("N");
        var embedded = new StubEmbeddedYouTubeAuthDialog();
        var login = new YouTubeAccountLogin(
            ytSettings,
            ytStore,
            oauth,
            new StubShellLauncher(),
            TimeProvider.System,
            embeddedYouTubeAuth: embedded);

        embedded.NextResult = EmbeddedYouTubeAuthResult.Completed(
            new YouTubeOAuthFlowResult("yt-acc-1", "yt-ref-1", [YouTubeScopes.ForceSsl], "UC-101", "AliceYT", 3600)
            {
                BrowserProfileName = embeddedProfile,
            });

        var firstResult = await login.AuthorizeAsync(new(
            [PlatformAuthRole.Bot],
            AccountId: null,
            ContextId: null,
            Scopes: [],
            UseSystemBrowser: false));

        var afterEmbedded = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, ytAccountsPath).ListAccounts();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResult.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(embedded.LastRequest?.BrowserProfileName, Is.Null);
            Assert.That(afterEmbedded, Has.Count.EqualTo(1));
            Assert.That(afterEmbedded[0].Authorizations[0].ChatBrowserProfile?.ProfileName, Is.EqualTo(embeddedProfile));
        }

        embedded.NextResult = EmbeddedYouTubeAuthResult.Canceled("Авторизация отменена");
        var cancelResult = await login.AuthorizeAsync(new(
            [PlatformAuthRole.Bot],
            AccountId: "UC-101",
            ContextId: AuthContextIds.Default,
            Scopes: [],
            UseSystemBrowser: false));

        oauth.NextSystemFlow = new YouTubeOAuthFlowResult("yt-acc-2", "yt-ref-2", [YouTubeScopes.ForceSsl], "UC-101", "AliceYT", 3600);
        var systemResult = await login.AuthorizeAsync(new(
            [PlatformAuthRole.Bot],
            AccountId: "UC-101",
            ContextId: AuthContextIds.Default,
            Scopes: [],
            UseSystemBrowser: true));

        var reloaded = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, ytAccountsPath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelResult.ChangedAuthorizations, Is.Empty);
            Assert.That(embedded.LastRequest?.BrowserProfileName, Is.EqualTo(embeddedProfile));
            Assert.That(systemResult.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(reloaded.Load(PlatformAuthRole.Bot).AccessToken, Is.EqualTo("yt-acc-2"));
            Assert.That(reloaded.Load(PlatformAuthRole.Bot).BrowserProfileName, Is.EqualTo(embeddedProfile));
        }
    }

    [Test]
    public async Task ChatTile_ListsByNameAndRole_PersistsRestoresAndSwitchesProfilesAcrossInstances()
    {
        var accountsPath = Path.Combine(_tempDir, "accounts-tile.json");
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-tile.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var uiSettings = new MemorySettings();
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);

        var profileAlice = Guid.NewGuid().ToString("N");
        var profileBob = Guid.NewGuid().ToString("N");
        var profileCharlie = Guid.NewGuid().ToString("N");

        var accounts = new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath);
        accounts.UpsertContexts(
        [
            (PlatformAuthRole.Broadcaster, AuthContextIds.Default, "alice", new TwitchAccountSettings
            {
                AccessToken = "tok-a",
                UserId = "101",
                Login = "alice",
                BrowserProfileName = profileAlice,
            }),
            (PlatformAuthRole.Bot, AuthContextIds.Default, "bob_bot", new TwitchAccountSettings
            {
                AccessToken = "tok-b",
                UserId = "202",
                Login = "bob_bot",
                BrowserProfileName = profileBob,
            }),
            (PlatformAuthRole.Bot, "tw-bot-303", "charlie", new TwitchAccountSettings
            {
                AccessToken = "tok-c",
                UserId = "303",
                Login = "charlie",
            }),
        ]);

        var registry = new ChatPlatformRegistry([new StubTwitchPlatform()]);
        var twitchLogin = new TwitchAccountLogin(
            settings,
            accounts,
            new StubTwitchOAuthService(),
            new StubShellLauncher(),
            TimeProvider.System,
            webChatLoginDialog: new StubWebChatLoginDialog(PlatformWebChatLoginResult.Completed(profileCharlie)),
            eventBus: bus);

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            uiSettings: uiSettings,
            accountDirectories: [accounts],
            accountLogins: [twitchLogin]);

        var openEvents = new List<(string? ProfileName, bool Reload)>();
        tile.OpenRequested += (pane, reload) => openEvents.Add((pane.SelectedAccount?.BrowserProfile?.ProfileName, reload));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.AccountChoices.Select(static o => o.Label), Is.EqualTo(new[]
            {
                "Сеанс бота",
                "alice (стример)",
                "bob_bot (бот)",
                "charlie (бот)",
            }));
            Assert.That(tile.PrimaryChat.SelectedAccount?.Id, Is.Empty);
        }

        tile.PrimaryChat.SelectedAccount = tile.PrimaryChat.AccountChoices.Single(static o => o.Id == "101");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(uiSettings.GetStringValue(SettingsKeys.ChatTileAccountPrefix + "twitch"), Is.EqualTo("101"));
            Assert.That(openEvents[^1], Is.EqualTo((profileAlice, false)));
            Assert.That(tile.PrimaryChat.CanSignInBrowser, Is.False);
            Assert.That(tile.PrimaryChat.CanResetBrowserSession, Is.True);
        }

        tile.PrimaryChat.SelectedAccount = tile.PrimaryChat.AccountChoices.Single(static o => o.Id == "202");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(uiSettings.GetStringValue(SettingsKeys.ChatTileAccountPrefix + "twitch"), Is.EqualTo("202"));
            Assert.That(openEvents[^1], Is.EqualTo((profileBob, false)));
        }

        using var restoredTile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            displayStore,
            platformRegistry: registry,
            uiSettings: uiSettings,
            accountDirectories: [new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath)],
            accountLogins: [twitchLogin]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restoredTile.PrimaryChat.SelectedAccount?.Id, Is.EqualTo("202"));
            Assert.That(restoredTile.PrimaryChat.SelectedAccount?.Label, Is.EqualTo("bob_bot (бот)"));
            Assert.That(restoredTile.PrimaryChat.SelectedAccount?.BrowserProfile?.ProfileName, Is.EqualTo(profileBob));
        }

        tile.PrimaryChat.SelectedAccount = tile.PrimaryChat.AccountChoices.Single(static o => o.Id == "303");
        Assert.That(tile.PrimaryChat.CanSignInBrowser, Is.True);
        await tile.PrimaryChat.SignInBrowserCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.SelectedAccount?.BrowserProfile?.ProfileName, Is.EqualTo(profileCharlie));
            Assert.That(openEvents[^1], Is.EqualTo((profileCharlie, true)));
            Assert.That(new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath)
                .Load(PlatformAuthRole.Bot, "tw-bot-303").BrowserProfileName, Is.EqualTo(profileCharlie));
        }
    }

    [Test]
    public void ChatTile_PersistsAndRestoresSelectedAccountAcrossFileBackedSettingsStoreRestart()
    {
        var accountsPath = Path.Combine(_tempDir, "accounts-restart.json");
        var uiSettingsPath = Path.Combine(_tempDir, "ui-preferences.toml");
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-restart.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var registry = new ChatPlatformRegistry([new StubTwitchPlatform()]);

        var profileAlice = Guid.NewGuid().ToString("N");
        var profileBob = Guid.NewGuid().ToString("N");

        var accounts = new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath);
        accounts.UpsertContexts(
        [
            (PlatformAuthRole.Broadcaster, AuthContextIds.Default, "alice", new TwitchAccountSettings
            {
                AccessToken = "tok-a",
                UserId = "101",
                Login = "alice",
                BrowserProfileName = profileAlice,
            }),
            (PlatformAuthRole.Bot, AuthContextIds.Default, "bob_bot", new TwitchAccountSettings
            {
                AccessToken = "tok-b",
                UserId = "202",
                Login = "bob_bot",
                BrowserProfileName = profileBob,
            }),
        ]);

        var firstUiSettings = new SettingsStore(uiSettingsPath);
        try
        {
            using var firstTile = new ChatDisplayTileViewModel(
                settings,
                new StubTargetChannelProvider(),
                NullLogger<ChatDisplayTileViewModel>.Instance,
                new StubShellLauncher(),
                new StubDialogService(),
                new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
                displayStore,
                platformRegistry: registry,
                uiSettings: firstUiSettings,
                accountDirectories: [accounts]);

            firstTile.PrimaryChat.SelectedAccount = firstTile.PrimaryChat.AccountChoices.Single(static o => o.Id == "202");
        }
        finally
        {
            firstUiSettings.Close();
        }

        var reloadedUiSettings = new SettingsStore(uiSettingsPath);
        try
        {
            using var restartedTile = new ChatDisplayTileViewModel(
                settings,
                new StubTargetChannelProvider(),
                NullLogger<ChatDisplayTileViewModel>.Instance,
                new StubShellLauncher(),
                new StubDialogService(),
                new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
                displayStore,
                platformRegistry: registry,
                uiSettings: reloadedUiSettings,
                accountDirectories: [new AccountsStore(NullLogger<AccountsStore>.Instance, accountsPath)]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(reloadedUiSettings.GetStringValue(SettingsKeys.ChatTileAccountPrefix + "twitch"), Is.EqualTo("202"));
                Assert.That(restartedTile.PrimaryChat.SelectedAccount?.Id, Is.EqualTo("202"));
                Assert.That(restartedTile.PrimaryChat.SelectedAccount?.Label, Is.EqualTo("bob_bot (бот)"));
                Assert.That(restartedTile.PrimaryChat.SelectedAccount?.BrowserProfile?.ProfileName, Is.EqualTo(profileBob));
            }
        }
        finally
        {
            reloadedUiSettings.Close();
        }
    }

    [Test]
    public async Task ChatTile_SupportsThirdPlatformAccountAdapterWithoutPanelEdits()
    {
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-vk.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var uiSettings = new MemorySettings();
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);

        var vkProfile = Guid.NewGuid().ToString("N");
        var vkDirectory = new StubPlatformAccountDirectory(StreamingPlatform.VkLive, _tempDir);
        var vkLogin = new StubPlatformAccountLogin(StreamingPlatform.VkLive, vkDirectory, vkProfile);
        var registry = new ChatPlatformRegistry([new StubThirdPlatform(StreamingPlatform.VkLive, "VK Live")]);

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            uiSettings: uiSettings,
            accountDirectories: [vkDirectory],
            accountLogins: [vkLogin]);

        var openEvents = new List<(string? ProfileName, bool Reload)>();
        tile.OpenRequested += (pane, reload) => openEvents.Add((pane.SelectedAccount?.BrowserProfile?.ProfileName, reload));

        var vkAccount = tile.PrimaryChat.AccountChoices.Single(static o => o.Id == "vk-1");
        Assert.That(vkAccount.Label, Is.EqualTo("VKBot (бот)"));
        tile.PrimaryChat.SelectedAccount = vkAccount;

        Assert.That(tile.PrimaryChat.CanSignInBrowser, Is.True);
        await tile.PrimaryChat.SignInBrowserCommand.ExecuteAsync(null);

        using var restoredTile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            displayStore,
            platformRegistry: registry,
            uiSettings: uiSettings,
            accountDirectories: [vkDirectory],
            accountLogins: [vkLogin]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vkLogin.SignInCalls, Is.EqualTo(1));
            Assert.That(uiSettings.GetStringValue(SettingsKeys.ChatTileAccountPrefix + "vklive"), Is.EqualTo("vk-1"));
            Assert.That(openEvents[^1], Is.EqualTo((vkProfile, true)));
            Assert.That(restoredTile.PrimaryChat.SelectedAccount?.Id, Is.EqualTo("vk-1"));
            Assert.That(restoredTile.PrimaryChat.SelectedAccount?.BrowserProfile?.ProfileName, Is.EqualTo(vkProfile));
        }
    }

    private sealed class StubTwitchPlatform : IChatPlatform
    {
        public StreamingPlatform Id => StreamingPlatform.Twitch;
        public string DisplayName => "Twitch";
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public bool RequiresOnlineStreamForNativeChat => false;
        public string BuildNativeChatUrl(StreamInfo? stream, string? targetChannelLogin, bool isDarkTheme) =>
            $"https://www.twitch.tv/popout/{targetChannelLogin}/chat";
    }

    private sealed class StubThirdPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public bool RequiresOnlineStreamForNativeChat => false;
        public string BuildNativeChatUrl(StreamInfo? stream, string? targetChannelLogin, bool isDarkTheme) =>
            "https://live.vkvideo.ru/chat/demo";
    }

    private sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Online;
        public StreamInfo CurrentStream { get; } = new() { Id = "stream-1", Title = "Live" };
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, CurrentStream, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubPlatformAccountDirectory(StreamingPlatform platform, string userDataFolder) : IPlatformAccountDirectory
    {
        private string? _profileName;

        public StreamingPlatform Platform => platform;
        public bool SupportsChatBrowserProfile => true;

        public IReadOnlyList<PlatformAccount> ListAccounts()
        {
            var profile = _profileName is null ? null : new PlatformChatBrowserProfile(userDataFolder, _profileName);
            return
            [
                new PlatformAccount(
                    new(platform, "vk-1"),
                    "VKBot",
                    [
                        new AuthContextSummary("default", PlatformAuthRole.Bot, "VKBot", "vk-1", "VKBot", HasToken: true, IsDefault: true)
                        {
                            ChatBrowserProfile = profile,
                        },
                    ]),
            ];
        }

        public IRoleAccountSettings? LoadAuthorization(PlatformAuthRole role, string contextId) => null;
        public IReadOnlyList<PlatformAccountOperation> GetPermissions(PlatformAuthRole role) => [];
        public bool VerifyPersistedAuthorization(PlatformAuthRole role, string contextId, string accountId) => true;

        public bool SetChatBrowserProfile(string accountId, string? profileName)
        {
            if (accountId != "vk-1")
            {
                return false;
            }

            _profileName = profileName;
            return true;
        }
    }

    private sealed class StubPlatformAccountLogin(
        StreamingPlatform platform,
        IPlatformAccountDirectory directory,
        string profileName) : IPlatformAccountLogin
    {
        public int SignInCalls { get; private set; }
        public StreamingPlatform Platform => platform;
        public bool CanAuthorize => false;
        public bool SupportsEmbeddedBrowser => false;
        public bool SupportsWebChatSignIn => true;

        public Task<PlatformAccountLoginResult> AuthorizeAsync(PlatformAccountLoginRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PlatformWebChatSignInResult> SignInWebChatAsync(string accountId, string accountLabel)
        {
            SignInCalls++;
            var written = directory.SetChatBrowserProfile(accountId, profileName);
            return Task.FromResult(new PlatformWebChatSignInResult(
                PlatformWebChatLoginOutcome.Completed,
                profileName,
                written,
                null,
                StatusSeverity.Success));
        }
    }

    private sealed class StubEmbeddedTwitchAuthDialog : IEmbeddedTwitchAuthDialog
    {
        public EmbeddedTwitchAuthResult NextResult { get; set; } = EmbeddedTwitchAuthResult.Canceled("Отменено");

        public Task<EmbeddedTwitchAuthResult> AuthorizeAsync(EmbeddedTwitchAuthRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextResult);
    }

    private sealed class StubEmbeddedYouTubeAuthDialog : IEmbeddedYouTubeAuthDialog
    {
        public EmbeddedYouTubeAuthResult NextResult { get; set; } = EmbeddedYouTubeAuthResult.Canceled("Отменено");

        public EmbeddedYouTubeAuthRequest? LastRequest { get; private set; }

        public Task<EmbeddedYouTubeAuthResult> AuthorizeAsync(EmbeddedYouTubeAuthRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(NextResult);
        }
    }

    private sealed class StubTwitchOAuthService : ITwitchOAuthService
    {
        public event Action<PlatformAuthRole, string>? StatusChanged
        {
            add { }
            remove { }
        }

        public OAuthFlowResult? NextSystemFlow { get; set; }

        public Task<OAuthFlowResult> StartOAuthFlowToDraftAsync(
            PlatformAuthRole role,
            string clientId,
            string clientSecret,
            string[]? scopes,
            string? redirectUri,
            Action<string> onAuthUrlReady,
            bool checkBroadcasterChannel = true,
            CancellationToken ct = default) =>
            Task.FromResult(NextSystemFlow ?? throw new InvalidOperationException("No system flow configured."));

        public Task<string> StartOAuthFlowAsync(PlatformAuthRole role, string clientId, string clientSecret, string[]? scopes, string? redirectUri, Action<string> onAuthUrlReady, bool checkBroadcasterChannel = true, CancellationToken ct = default) => throw new NotSupportedException();
        public void SetAuthResult(string code, string? state) => throw new NotSupportedException();
        public void SetAuthError(Exception exception) => throw new NotSupportedException();
        public Task<bool> IsTokenValidAsync(string token, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenValidationInfo?> ValidateAsync(string token, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> RefreshTokenAsync(PlatformAuthRole role, string clientId, string clientSecret, string refreshToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> GetAccessTokenAsync(PlatformAuthRole role, CancellationToken ct = default) => throw new NotSupportedException();
        public void UpdateSettings(PlatformAuthRole role, string accessToken, string refreshToken, IEnumerable<string>? newScopes, string login, string userId, int expiresInSeconds = 0, bool publishAuthorizationRefreshed = false) => throw new NotSupportedException();
        public void ClearTokens(PlatformAuthRole role) => throw new NotSupportedException();
    }

    private sealed class StubYouTubeOAuthService : IYouTubeOAuthService
    {
        public event Action<PlatformAuthRole, string>? StatusChanged
        {
            add { }
            remove { }
        }

        public YouTubeOAuthFlowResult? NextSystemFlow { get; set; }

        public Task<YouTubeOAuthFlowResult> StartOAuthFlowToDraftAsync(
            PlatformAuthRole role,
            string clientId,
            string clientSecret,
            string[]? scopes,
            Action<string> onAuthUrlReady,
            CancellationToken ct = default) =>
            Task.FromResult(NextSystemFlow ?? throw new InvalidOperationException("No system flow configured."));

        public Task<YouTubeOAuthFlowResult> StartOAuthFlowAsync(PlatformAuthRole role, string clientId, string clientSecret, string[]? scopes, Action<string> onAuthUrlReady, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> RefreshTokenAsync(PlatformAuthRole role, string clientId, string clientSecret, string refreshToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> GetAccessTokenAsync(PlatformAuthRole role, CancellationToken ct = default) => throw new NotSupportedException();
        public bool TryClearAccessToken(PlatformAuthRole role, string expectedToken) => throw new NotSupportedException();
        public void ClearAccount(PlatformAuthRole role, bool publishAuthorizationRefreshed = false) => throw new NotSupportedException();
    }

    private sealed class StubWebChatLoginDialog(PlatformWebChatLoginResult result) : IPlatformWebChatLoginDialog
    {
        public Task<PlatformWebChatLoginResult> SignInAsync(PlatformWebChatLoginRequest request) => Task.FromResult(result);
    }

    private sealed class StubTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("chan", "chan", false, true);
        public void BeginSession() { }
        public void EndSession() { }
    }

    private sealed class StubShellLauncher : IShellLauncher
    {
        public bool Open(string pathOrUrl) => true;
        public bool Reveal(string path) => true;
        public bool Start(string executable, params string[] arguments) => true;
    }

    private sealed class StubDialogService : IDialogService
    {
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => false;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => false;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }
}

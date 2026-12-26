using KeepShell.Services;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Settings;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.IO;
using System.Reflection;

namespace PoproshaykaBot.Wpf.Tests.Settings;

internal static class MultistreamSettingsTestSupport
{
    internal sealed class TestHarness : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("poproshayka-ms-tests-");
        private readonly BotConnectionManager _connection;

        public TestHarness(TimeSpan? debounceDelay = null, bool isHeadless = true)
        {
            var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
            var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube");
            var registry = new ChatPlatformRegistry([twitch, youtube]);
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var dispatcher = new ManualUiDispatcher();
            var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
            var launcher = DispatchProxy.Create<IShellLauncher, InertProxy>();

            Dispatcher = dispatcher;
            Manager = new(NullLogger<SettingsManager>.Instance, Path.Combine(_root.FullName, "settings.json"));
            CatalogStore = new(filePath: Path.Combine(_root.FullName, "channels.json"));
            AccountsStore = new(filePath: Path.Combine(_root.FullName, "accounts.json"));
            YouTubeSettingsStore = new(filePath: Path.Combine(_root.FullName, "youtube.json"));
            YouTubeAccountsStore = new(filePath: Path.Combine(_root.FullName, "youtube-accounts.json"));
            PlatformLifecycleStore = new(filePath: Path.Combine(_root.FullName, "platform-lifecycle.json"));

            TwitchLogin = new StubAccountLogin(new TwitchAccountLogin(Manager, AccountsStore, null, null, TimeProvider.System));
            YouTubeLogin = new StubAccountLogin(new YouTubeAccountLogin(YouTubeSettingsStore, YouTubeAccountsStore, null, null, TimeProvider.System));
            YouTubeAdapter = new StubChannelAdapter(StreamingPlatform.YouTube, () => YouTubeAccountsStore.ListAccounts());
            var twitchAdapter = new StubChannelAdapter(StreamingPlatform.Twitch, () => AccountsStore.ListAccounts());

            Basic = new();
            RateLimiting = new();
            OAuth = new(
                DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
                AccountsStore,
                dialogs,
                launcher,
                DispatchProxy.Create<IEmbeddedTwitchAuthDialog, InertProxy>(),
                dispatcher,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            YouTube = new(
                DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
                launcher,
                dialogs,
                dispatcher,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            BotLifecycle = new(registry);
            Catalog = new(
                CatalogStore,
                [twitchAdapter, YouTubeAdapter],
                AccountsStore,
                YouTubeAccountsStore,
                twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
                youtubeOAuth: DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
                settingsManager: Manager,
                youtubeSettingsStore: YouTubeSettingsStore,
                shellLauncher: launcher,
                platformRegistry: registry,
                uiDispatcher: dispatcher,
                textEditDebounceDelay: debounceDelay);
            Groups = new(CatalogStore, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance));
            AccountsSection = new(
                CatalogStore,
                AccountsStore,
                YouTubeAccountsStore,
                twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
                youtubeOAuth: DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
                settingsManager: Manager,
                youtubeSettingsStore: YouTubeSettingsStore,
                shellLauncher: launcher,
                dialogService: dialogs,
                accountLogins: [TwitchLogin, YouTubeLogin],
                eventBus: bus,
                platformRegistry: registry,
                uiDispatcher: dispatcher,
                manualEditDebounceDelay: debounceDelay);

            var server = new KestrelHttpServer(null!, Manager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
            Settings = new(
                [
                    new BasicSettingsSectionContributor(Basic, RateLimiting, new(), Manager, new StubTargetChannelProvider()),
                    new TwitchConnectionSettingsContributor(OAuth, AccountsStore, Manager, NullLogger<TwitchConnectionSettingsContributor>.Instance),
                    new YouTubeConnectionSettingsContributor(YouTube, YouTubeSettingsStore, YouTubeAccountsStore),
                    new StreamSettingsSectionContributor(
                        new(),
                        BotLifecycle,
                        new(new(filePath: Path.Combine(_root.FullName, "polls.json")), TimeProvider.System),
                        PlatformLifecycleStore),
                    new ChannelsSettingsSectionContributor(Catalog, Groups, CatalogStore),
                ],
                Manager,
                server,
                bus,
                NullLogger<SettingsPageViewModel>.Instance,
                dialogs,
                new MemorySettings(),
                platformRegistry: registry);

            _connection = new(new AppHost([], NullLogger<AppHost>.Instance), [], null, bus, NullLogger<BotConnectionManager>.Instance);
            Status = new(registry, CatalogStore, _connection, new PlatformAuthRegistry([]), [], bus, dispatcher, YouTubeSettingsStore);
            CredentialsValidator = new StubCredentialsValidator();
            QuotaGovernor = new StubQuotaGovernor();

            Page = new(
                Settings,
                Status,
                [new YouTubeMultistreamPlatformControls(Settings)],
                AccountsSection,
                YouTubeSettingsStore,
                CatalogStore,
                AccountsStore,
                YouTubeAccountsStore,
                PlatformLifecycleStore,
                new StubTargetChannelProvider(),
                CredentialsValidator,
                QuotaGovernor,
                dispatcher,
                TimeProvider.System,
                NullLoggerFactory.Instance,
                debounceDelay,
                () => isHeadless);
        }

        public ManualUiDispatcher Dispatcher { get; }
        public string SettingsFilePath => Path.Combine(_root.FullName, "settings.json");
        public string CatalogFilePath => Path.Combine(_root.FullName, "channels.json");
        public string AccountsFilePath => Path.Combine(_root.FullName, "accounts.json");
        public string YouTubeSettingsFilePath => Path.Combine(_root.FullName, "youtube.json");
        public string YouTubeAccountsFilePath => Path.Combine(_root.FullName, "youtube-accounts.json");
        public SettingsManager Manager { get; }
        public ChannelCatalogStore CatalogStore { get; }
        public AccountsStore AccountsStore { get; }
        public YouTubeSettingsStore YouTubeSettingsStore { get; }
        public YouTubeAccountsStore YouTubeAccountsStore { get; }
        public PlatformLifecycleSettingsStore PlatformLifecycleStore { get; }
        public BasicSettingsSectionViewModel Basic { get; }
        public RateLimitingSettingsViewModel RateLimiting { get; }
        public OAuthSettingsViewModel OAuth { get; }
        public YouTubeSettingsSectionViewModel YouTube { get; }
        public BotLifecycleAutomationSectionViewModel BotLifecycle { get; }
        public ChannelCatalogSettingsSectionViewModel Catalog { get; }
        public ChannelGroupsSettingsSectionViewModel Groups { get; }
        public PlatformAccountsSectionViewModel AccountsSection { get; }
        public SettingsPageViewModel Settings { get; }
        public MultistreamTileViewModel Status { get; }
        public MultistreamPageViewModel Page { get; }
        public MultistreamAutosaveCoordinator Autosave => Page.Autosave;
        public StubAccountLogin TwitchLogin { get; }
        public StubAccountLogin YouTubeLogin { get; }
        public StubChannelAdapter YouTubeAdapter { get; }
        public StubCredentialsValidator CredentialsValidator { get; }
        public StubQuotaGovernor QuotaGovernor { get; }

        public async ValueTask DisposeAsync()
        {
            Page.Dispose();
            AccountsSection.Dispose();
            Status.Dispose();
            Settings.Dispose();
            await _connection.DisposeAsync();
            _root.Delete(recursive: true);
        }
    }

    internal sealed class StubAccountLogin(IPlatformAccountLogin adapter) : IPlatformAccountLogin
    {
        public StreamingPlatform Platform => adapter.Platform;
        public RoleScopeAssessment EvaluateRoleScopes(PlatformAuthRole role, IReadOnlySet<string> grantedScopes) =>
            adapter.EvaluateRoleScopes(role, grantedScopes);
        public bool CanAuthorize => true;
        public bool SupportsEmbeddedBrowser => false;
        public bool SupportsTokenValidation => true;
        public bool SupportsEditableScopes => true;

        public Func<PlatformAuthRole, string, bool, CancellationToken, Task<PlatformTokenValidationResult>>? ValidateHandler { get; set; }
        public Func<PlatformAuthRole, string, string, CancellationToken, Task<PlatformTokenRefreshResult>>? RefreshHandler { get; set; }
        public Func<PlatformAuthRole, string, PlatformManualTokenEdits, PlatformManualEditResult>? ManualEditHandler { get; set; }

        public Task<PlatformAccountLoginResult> AuthorizeAsync(PlatformAccountLoginRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PlatformAccountLoginResult("OK", StatusSeverity.Success, []));

        public Task<PlatformTokenValidationResult> ValidateTokenAsync(
            PlatformAuthRole role, string accessToken, CancellationToken ct = default) =>
            ValidateTokenAsync(role, accessToken, resolveIdentity: false, ct);

        public Task<PlatformTokenValidationResult> ValidateTokenAsync(
            PlatformAuthRole role,
            string accessToken,
            bool resolveIdentity,
            CancellationToken ct = default) =>
            ValidateHandler is not null
                ? ValidateHandler(role, accessToken, resolveIdentity, ct)
                : Task.FromResult(new PlatformTokenValidationResult("OK", StatusSeverity.Success, true));

        public PlatformManualEditResult SaveManualEdits(
            PlatformAuthRole role,
            string contextId,
            PlatformManualTokenEdits edits) =>
            ManualEditHandler?.Invoke(role, contextId, edits)
            ?? new(true, true, false, "Сохранено", StatusSeverity.Success);

        public Task<PlatformTokenRefreshResult> RefreshTokenAsync(
            PlatformAuthRole role,
            string contextId,
            string refreshToken,
            CancellationToken ct = default) =>
            RefreshHandler?.Invoke(role, contextId, refreshToken, ct)
            ?? Task.FromResult(new PlatformTokenRefreshResult(false, false, "Обновление недоступно.", StatusSeverity.Info));
    }

    internal sealed class StubChannelAdapter(
        StreamingPlatform platform,
        Func<IReadOnlyList<PlatformAccount>> listAccounts) : IPlatformChannelAdapter
    {
        public StreamingPlatform Platform => platform;
        public PlatformCapabilities Capabilities => PlatformCapabilities.MultiChannelMonitoring | PlatformCapabilities.BackgroundStreamMonitoring;
        public Func<ChannelKey, PlatformAuthRole, string, ChannelAccessVerification>? VerifyHandler { get; set; }
        public Func<ChannelKey, PlatformAuthRole, string, CancellationToken, Task<ChannelAccessVerification>>? AsyncVerifyHandler { get; set; }

        public IReadOnlyList<PlatformAccount> ListAccounts() => listAccounts();
        public ResolvedChannelIdentity? ResolvedChannel { get; set; }
        public Task<ResolvedChannelIdentity?> ResolveChannelIdentityAsync(string rawInput, string? preferredContextId, CancellationToken cancellationToken) =>
            Task.FromResult(ResolvedChannel);

        public Task<ChannelAccessVerification> VerifyChannelAccessAsync(ChannelKey channel, PlatformAuthRole role, string contextId, CancellationToken cancellationToken) =>
            AsyncVerifyHandler is not null
                ? AsyncVerifyHandler(channel, role, contextId, cancellationToken)
                : Task.FromResult(VerifyHandler is not null ? VerifyHandler(channel, role, contextId) : new ChannelAccessVerification(true, "UC_BOT"));

        public Task<ChannelLiveProbeResult> ProbeChannelLiveAsync(ChannelCatalogEntry channel, CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelLiveProbeResult(false, false, null));
    }

    internal sealed class StubCredentialsValidator : IClientCredentialsValidator
    {
        public Func<string, string, CancellationToken, Task<ClientCredentialsValidationResult>>? Handler { get; set; }

        public Task<ClientCredentialsValidationResult> ValidateAsync(string clientId, string clientSecret, CancellationToken cancellationToken) =>
            Handler is not null ? Handler(clientId, clientSecret, cancellationToken) : Task.FromResult(ClientCredentialsValidationResult.Valid);
    }

    internal sealed class StubQuotaGovernor : IYouTubeQuotaGovernor
    {
        public YouTubeQuotaStatus Status { get; set; } = new(
            "proj",
            new DateOnly(2026, 12, 1),
            DateTimeOffset.UtcNow.AddHours(6),
            10000,
            0,
            0,
            0,
            0,
            10000,
            false,
            YouTubeQuotaReliability.Reliable,
            true);

        public bool CanAfford(YouTubeQuotaPriority priority, int cost) => true;
        public bool TryReserve(PlatformAuthRole role, YouTubeQuotaPriority priority, int cost, out YouTubeQuotaLease lease, YouTubeQuotaCategory category = YouTubeQuotaCategory.Other)
        {
            lease = default!;
            return true;
        }
        public void MarkExhaustedFromServer(PlatformAuthRole role) { }
        public YouTubeQuotaStatus CaptureDiagnostics() => Status;
    }

    internal sealed class StubPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.MultiChannelMonitoring | PlatformCapabilities.BackgroundStreamMonitoring;
        public bool IsEnabled => true;
        public bool IsConnected => false;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
    }

    internal sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Offline;
        public StreamInfo? CurrentStream => null;
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, null, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    internal sealed class StubTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("channel", "channel", false, true);
        public void BeginSession() { }
        public void EndSession() { }
    }

    public class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod is not null && targetMethod.ReturnType != typeof(void) && targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
    }

    internal sealed class StubYouTubeAccountDirectory(YouTubeAccountSettings settings) : IPlatformAccountDirectory
    {
        public StreamingPlatform Platform => StreamingPlatform.YouTube;
        public bool CanRemove => false;

        public IReadOnlyList<PlatformAccount> ListAccounts() =>
        [
            new(
                new(StreamingPlatform.YouTube, "pending-yt"),
                "BotYT",
                [new AuthContextSummary(AuthContextIds.Default, PlatformAuthRole.Bot, "BotYT", "pending-yt", "BotYT", true, true)]),
        ];

        public IRoleAccountSettings? LoadAuthorization(PlatformAuthRole role, string contextId) =>
            role == PlatformAuthRole.Bot ? settings : null;

        public IReadOnlyList<PlatformAccountOperation> GetPermissions(PlatformAuthRole role) => [];
        public bool VerifyPersistedAuthorization(PlatformAuthRole role, string contextId, string accountId) => true;
        public (IReadOnlyList<(PlatformAuthRole Role, string ContextId)> Removed, bool Written) RemoveAccount(string accountId) => ([], false);
        public (IReadOnlyList<string> RemovedContextIds, bool Written) RemoveAccountRole(string accountId, PlatformAuthRole role) => ([], false);
    }
}

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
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

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public sealed partial class PlatformAccountsSectionViewModel : ObservableObject, IDisposable
{
    private const string ManualWriteFailedNotice = "Не удалось записать правки токена. Они останутся в черновике.";

    private readonly ChannelCatalogStore _catalogStore;
    private readonly SettingsManager? _settingsManager;
    private readonly YouTubeSettingsStore? _youtubeSettingsStore;
    private readonly YouTubeAccountsStore? _youtubeAccountsStore;
    private readonly IDialogService? _dialogService;
    private readonly IEventBus? _eventBus;
    private readonly IDisposable? _authorizationSubscription;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PlatformAccountsSectionViewModel>? _logger;
    private readonly IChatPlatformRegistry? _platformRegistry;
    private readonly IReadOnlyDictionary<StreamingPlatform, IPlatformAccountDirectory> _accountDirectories;
    private readonly IReadOnlyDictionary<StreamingPlatform, IPlatformAccountLogin> _accountLogins;
    private readonly IPlatformAuthRegistry? _authRegistry;
    private readonly IUiDispatcher? _uiDispatcher;
    private readonly TimeSpan _manualEditDebounceDelay;
    private readonly IUiTimer? _manualEditTimer;
    private readonly Dictionary<StreamingPlatform, Func<string?>> _unsavedCredentialChecks = [];
    private readonly Dictionary<StreamingPlatform, (string Message, StatusSeverity Severity)> _refreshNotices = [];
    private readonly Dictionary<GrantDraftKey, GrantDraft> _unsavedDrafts = [];
    private OAuthSettingsViewModel? _twitchDraft;
    private YouTubeSettingsSectionViewModel? _youtubeDraft;
    private Func<bool>? _hasUnsavedStep1Changes;
    private CancellationTokenSource? _authorizationCts;
    private long _webChatAttempt;
    private CancellationTokenSource? _manualEditDelayCts;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlatformDisplayName), nameof(AccountsTitle), nameof(SupportsAccounts),
        nameof(CanAuthorize), nameof(SupportsBrowserToggle), nameof(SupportsWebChatAfterLogin),
        nameof(BrowserToggleHint), nameof(OAuthMethodHint), nameof(HasOAuthMethodHint),
        nameof(Step1DependencyNotice), nameof(HasStep1DependencyNotice))]
    [NotifyCanExecuteChangedFor(nameof(AuthorizeCombinedCommand), nameof(AuthorizeBotCommand), nameof(AuthorizeBroadcasterCommand))]
    private StreamingPlatform _selectedPlatform = StreamingPlatform.Twitch;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditAccountCards))]
    [NotifyCanExecuteChangedFor(nameof(AuthorizeCombinedCommand), nameof(AuthorizeBotCommand), nameof(AuthorizeBroadcasterCommand), nameof(CancelAuthorizationCommand))]
    private bool _isAuthorizing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TechnicalModeButtonLabel))]
    private bool _isTechnicalMode;

    [ObservableProperty]
    private bool _useSystemBrowser;

    [ObservableProperty]
    private bool _connectWebChatAfterLogin = true;

    [ObservableProperty]
    private string? _statusNotice;

    [ObservableProperty]
    private StatusSeverity _statusNoticeSeverity;

    public PlatformAccountsSectionViewModel(
        ChannelCatalogStore catalogStore,
        AccountsStore? twitchAccountsStore = null,
        YouTubeAccountsStore? youtubeAccountsStore = null,
        ITwitchOAuthService? twitchOAuth = null,
        IYouTubeOAuthService? youtubeOAuth = null,
        SettingsManager? settingsManager = null,
        YouTubeSettingsStore? youtubeSettingsStore = null,
        IShellLauncher? shellLauncher = null,
        IDialogService? dialogService = null,
        IEventBus? eventBus = null,
        TimeProvider? timeProvider = null,
        IEmbeddedTwitchAuthDialog? embeddedTwitchAuth = null,
        ILogger<PlatformAccountsSectionViewModel>? logger = null,
        IChatPlatformRegistry? platformRegistry = null,
        IEnumerable<IPlatformAccountDirectory>? accountDirectories = null,
        IEnumerable<IPlatformAccountLogin>? accountLogins = null,
        IPlatformAuthRegistry? authRegistry = null,
        IPlatformWebChatLoginDialog? webChatLoginDialog = null,
        IEmbeddedYouTubeAuthDialog? embeddedYouTubeAuth = null,
        IUiDispatcher? uiDispatcher = null,
        TimeSpan? manualEditDebounceDelay = null)
    {
        ArgumentNullException.ThrowIfNull(catalogStore);
        _catalogStore = catalogStore;
        _settingsManager = settingsManager;
        _youtubeSettingsStore = youtubeSettingsStore;
        _youtubeAccountsStore = youtubeAccountsStore;
        _dialogService = dialogService;
        _eventBus = eventBus;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _platformRegistry = platformRegistry;
        _accountDirectories = PlatformAccountLoginDefaults.BuildDirectories(
            accountDirectories, twitchAccountsStore, youtubeAccountsStore);
        _accountLogins = PlatformAccountLoginDefaults.Build(
            accountLogins,
            settingsManager,
            twitchAccountsStore,
            twitchOAuth,
            youtubeSettingsStore,
            youtubeAccountsStore,
            youtubeOAuth,
            shellLauncher,
            _timeProvider,
            embeddedTwitchAuth,
            webChatLoginDialog,
            eventBus,
            embeddedYouTubeAuth);
        _authRegistry = authRegistry;
        _uiDispatcher = uiDispatcher;
        _manualEditDebounceDelay = manualEditDebounceDelay ?? TimeSpan.FromMilliseconds(500);
        if (_uiDispatcher is not null && _manualEditDebounceDelay > TimeSpan.Zero)
        {
            _manualEditTimer = _uiDispatcher.CreateAsyncTimer(
                _manualEditDebounceDelay,
                FlushManualEditsAsync,
                exception => _logger?.LogWarning(exception, "Ошибка автосохранения ручных правок токена"));
        }

        _authorizationSubscription = _eventBus?.SubscribeOnUi<PlatformAuthorizationRefreshed>(OnAuthorizationRefreshed);
    }

    public event EventHandler<StreamingPlatform>? AccountsChanged;

    public event Action<StreamingPlatform>? AccountStateChanged;

    public bool HasPendingManualEdits =>
        _unsavedDrafts.Count > 0 || Accounts.Any(static card => card.Grants.Any(static grant => grant.HasManualEdits));

    public ObservableCollection<PlatformAccountCardViewModel> Accounts { get; } = [];

    public int AccountCount => Accounts.Count;

    public bool HasAccounts => Accounts.Count > 0;

    public bool HasMultipleAccounts => Accounts.Count > 1;

    public bool CanEditAccountCards => !IsAuthorizing;

    public string PlatformDisplayName =>
        _platformRegistry?.Find(SelectedPlatform)?.DisplayName ?? PlatformVisuals.GetDisplayName(SelectedPlatform);

    public string AccountsTitle => $"Аккаунты {PlatformDisplayName}";

    public string TechnicalModeButtonLabel => IsTechnicalMode ? "Обычный вид" : "Технический вид";

    public bool SupportsAccounts => SupportsAccountsFor(SelectedPlatform);

    public bool SupportsBrowserToggle => _accountLogins.GetValueOrDefault(SelectedPlatform)?.SupportsEmbeddedBrowser == true;

    public bool SupportsWebChatAfterLogin => CanAuthorize && (_accountLogins.GetValueOrDefault(SelectedPlatform)?.SupportsWebChatSignIn == true);

    public string BrowserToggleHint =>
        _accountLogins.GetValueOrDefault(SelectedPlatform)?.OAuthMethod.HintText
        ?? "Дополнительный способ входа: по умолчанию используется встроенное окно, где сразу выполняется вход для чата в окне.";

    public string? OAuthMethodHint => CanAuthorize && !SupportsBrowserToggle
        ? _accountLogins.GetValueOrDefault(SelectedPlatform)?.OAuthMethod.HintText
        : null;

    public bool HasOAuthMethodHint => !string.IsNullOrWhiteSpace(OAuthMethodHint);

    public bool CanAuthorize => CanAuthorizePlatform(SelectedPlatform);

    public string? Step1DependencyNotice => GetStep1DependencyNotice(SelectedPlatform);

    public bool HasStep1DependencyNotice => !string.IsNullOrWhiteSpace(Step1DependencyNotice);

    public ICommand? SaveStep1Command { get; private set; }

    public bool CanSaveStep1 => SaveStep1Command is not null && _hasUnsavedStep1Changes?.Invoke() == true;

    public ICommand? OpenStep1Command { get; private set; }

    public string OpenStep1Label { get; private set; } = "Открыть «1. Доступ»";

    public bool CanOpenStep1 => OpenStep1Command is not null;

    internal void SetStep1Save(ICommand? saveCommand, Func<bool>? hasUnsavedChanges)
    {
        SaveStep1Command = saveCommand;
        _hasUnsavedStep1Changes = hasUnsavedChanges;
        OnPropertyChanged(nameof(SaveStep1Command));
        OnPropertyChanged(nameof(CanSaveStep1));
    }

    internal void SetStep1Navigation(ICommand? openStep1Command, string? label = null)
    {
        OpenStep1Command = openStep1Command;
        OpenStep1Label = string.IsNullOrWhiteSpace(label) ? "Открыть «1. Доступ»" : label;
        OnPropertyChanged(nameof(OpenStep1Command));
        OnPropertyChanged(nameof(OpenStep1Label));
        OnPropertyChanged(nameof(CanOpenStep1));
    }

    internal void RefreshStep1SaveState()
    {
        OnPropertyChanged(nameof(CanSaveStep1));
    }

    internal void SetCredentialDrafts(OAuthSettingsViewModel? twitch, YouTubeSettingsSectionViewModel? youtube)
    {
        if (_twitchDraft is not null)
        {
            _twitchDraft.SettingChanged -= OnCredentialDraftChanged;
        }

        if (_youtubeDraft is not null)
        {
            _youtubeDraft.SettingChanged -= OnCredentialDraftChanged;
        }

        _twitchDraft = twitch;
        _youtubeDraft = youtube;

        if (_twitchDraft is not null)
        {
            _twitchDraft.SettingChanged += OnCredentialDraftChanged;
        }

        if (_youtubeDraft is not null)
        {
            _youtubeDraft.SettingChanged += OnCredentialDraftChanged;
        }

        _unsavedCredentialChecks.Clear();
        if (twitch is not null && _settingsManager is not null)
        {
            _unsavedCredentialChecks[StreamingPlatform.Twitch] = () => GetStep1DependencyNotice(StreamingPlatform.Twitch);
        }

        if (youtube is not null && _youtubeSettingsStore is not null && _youtubeAccountsStore is not null)
        {
            _unsavedCredentialChecks[StreamingPlatform.YouTube] = () => GetStep1DependencyNotice(StreamingPlatform.YouTube);
        }

        RefreshCredentialDependency();
    }

    internal void RefreshCredentialDependency()
    {
        OnPropertyChanged(nameof(Step1DependencyNotice));
        OnPropertyChanged(nameof(HasStep1DependencyNotice));
    }

    private void OnCredentialDraftChanged(object? sender, EventArgs e) => RefreshCredentialDependency();

    private string? GetStep1DependencyNotice(StreamingPlatform platform) =>
        PlatformStep1Readiness.Evaluate(
                platform,
                _twitchDraft,
                _settingsManager,
                _youtubeDraft,
                _youtubeSettingsStore,
                _youtubeAccountsStore)
            .MissingReason;

    public bool SupportsAccountsFor(StreamingPlatform? platform) =>
        platform is { } id && _accountDirectories.ContainsKey(id);

    private bool CanAuthorizePlatform(StreamingPlatform platform) =>
        _accountLogins.GetValueOrDefault(platform)?.CanAuthorize == true;

    partial void OnSelectedPlatformChanged(StreamingPlatform value)
    {
        _webChatAttempt++;
        CancelActiveAuthorization(notice: null);
        StatusNotice = null;
        StatusNoticeSeverity = StatusSeverity.None;
        Load();
        if (_refreshNotices.Remove(value, out var notice))
        {
            SetNotice(notice.Message, notice.Severity);
        }

        if (_unsavedDrafts.Count > 0)
        {
            _ = UiAsync.RunGuardedAsync(
                FlushManualEditsAsync,
                exception => _logger?.LogWarning(exception, "Ошибка автосохранения ручных правок токена"));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _authorizationSubscription?.Dispose();
        StopManualEditDebounce();
        UnsubscribeAllGrants();
        if (_twitchDraft is not null)
        {
            _twitchDraft.SettingChanged -= OnCredentialDraftChanged;
        }

        if (_youtubeDraft is not null)
        {
            _youtubeDraft.SettingChanged -= OnCredentialDraftChanged;
        }

        CancelActiveAuthorization(notice: null, dispose: true);
    }

    public void Load() => LoadInternal(dropDraft: null);

    private void OnAuthorizationRefreshed(PlatformAuthorizationRefreshed change)
    {
        if (_disposed || SelectedPlatform != change.Platform
            || !_accountDirectories.TryGetValue(change.Platform, out var directory))
        {
            return;
        }

        var contextId = AuthContextIds.Normalize(change.ContextId);
        var hadCredentials = Accounts.SelectMany(static card => card.Grants).Any(grant =>
            grant.Role == change.Role && grant.ContextId == contextId
            && PlatformAuthRoles.HasCredentials(grant.InitialAccessToken, grant.InitialRefreshToken));
        if (hadCredentials && directory.LoadAuthorization(change.Role, contextId) is { } account
            && !PlatformAuthRoles.HasCredentials(account.AccessToken, account.RefreshToken))
        {
            Load();
            RaiseAccountsChanged(change.Platform);
        }
    }

    internal void DiscardUnsavedManualEdits()
    {
        StopManualEditDebounce();
        _unsavedDrafts.Clear();
        if (StatusNotice == ManualWriteFailedNotice)
        {
            StatusNotice = null;
        }

        LoadInternal(dropDraft: null, captureCurrentDrafts: false);
        OnPropertyChanged(nameof(HasPendingManualEdits));
    }

    private void LoadInternal(GrantDraftKey? dropDraft, bool captureCurrentDrafts = true)
    {
        if (captureCurrentDrafts)
        {
            CaptureUnsavedDrafts();
        }

        if (dropDraft is { } keyToDrop)
        {
            _unsavedDrafts.Remove(keyToDrop);
        }

        var expandedPermissions = Accounts.SelectMany(static card => card.Grants)
            .Where(static grant => grant.IsPermissionsExpanded)
            .Select(static grant => new GrantDraftKey(grant.Platform, grant.Role, grant.ContextId))
            .ToHashSet();

        UnsubscribeAllGrants();
        Accounts.Clear();
        if (!SupportsAccounts)
        {
            NotifyCountChanged();
            OnPropertyChanged(nameof(HasPendingManualEdits));
            return;
        }

        var platform = SelectedPlatform;
        var directory = _accountDirectories[platform];
        var login = _accountLogins.GetValueOrDefault(platform);
        var platformAccounts = directory.ListAccounts();
        var channels = _catalogStore.Load().Channels
            .Where(c => c.Platform == platform && c.IsConfigured)
            .ToArray();
        var now = _timeProvider.GetUtcNow();
        var canAuth = CanAuthorizePlatform(platform);
        var supportsWebChat = directory.SupportsChatBrowserProfile && login?.SupportsWebChatSignIn == true;
        var oauthMethodTitle = login?.OAuthMethod.MethodTitle;

        foreach (var account in platformAccounts)
        {
            var (grants, earliestRefreshExpiry) = BuildGrantViewModels(platform, account, channels, now, canAuth, login);
            foreach (var grant in grants)
            {
                grant.IsPermissionsExpanded = expandedPermissions.Contains(new(grant.Platform, grant.Role, grant.ContextId));
            }

            var assignedSummary = BuildAssignedChannelsSummary(account.Key.AccountId, channels);
            var hasWebChatSession = account.Authorizations.Any(static auth => auth.ChatBrowserProfile is not null);
            var (apiMethod, webChatMethod) = BuildAuthMethodDescriptors(grants, oauthMethodTitle, supportsWebChat, hasWebChatSession);
            var testingOAuthNotice = FormatTestingOAuthNotice(earliestRefreshExpiry, now);

            var card = new PlatformAccountCardViewModel(
                platform,
                account.Key.AccountId,
                account.DisplayName,
                assignedSummary,
                grants,
                canAuth,
                supportsWebChat,
                hasWebChatSession,
                apiMethod,
                webChatMethod,
                oauthMethodTitle,
                AddRoleForAccountAsync,
                SignOutAccountAsync,
                SignInWebChatAsync,
                ResetWebChatAsync)
            {
                CanRemove = directory.CanRemove,
                TestingOAuthNotice = testingOAuthNotice,
            };
            Accounts.Add(card);
        }

        NotifyCountChanged();
        OnPropertyChanged(nameof(HasPendingManualEdits));
    }

    private static (PlatformAuthMethodDescriptor ApiMethod, PlatformAuthMethodDescriptor? WebChatMethod) BuildAuthMethodDescriptors(
        IReadOnlyList<PlatformAccountGrantViewModel> grants,
        string? oauthMethodTitle,
        bool supportsWebChat,
        bool hasWebChatSession)
    {
        var anyReady = grants.Any(static g => g.TokenStatusSeverity == StatusSeverity.Success);
        var anyAttention = grants.Any(static g => g.TokenStatusSeverity == StatusSeverity.Warning);
        var anyInfo = grants.Any(static g => g.TokenStatusSeverity == StatusSeverity.Info);
        var rolesSummary = grants.Count > 0
            ? string.Join(", ", grants.Select(static g => g.RoleTitle))
            : "нет ролей";

        var (apiStatus, apiText) = anyAttention
            ? (PlatformAuthMethodStatus.Attention, $"{rolesSummary} · требуется внимание")
            : anyReady
                ? (PlatformAuthMethodStatus.Ready, $"{rolesSummary} · токены готовы")
                : anyInfo
                    ? (PlatformAuthMethodStatus.Ready, $"{rolesSummary} · обновится по refresh-токену")
                    : (PlatformAuthMethodStatus.Missing, "Токены отсутствуют");

        var apiMethod = new PlatformAuthMethodDescriptor("api-oauth", "API / OAuth", apiStatus, apiText, oauthMethodTitle);
        PlatformAuthMethodDescriptor? webChatMethod = supportsWebChat
            ? new(
                "web-chat",
                "Вход для чата в окне",
                hasWebChatSession ? PlatformAuthMethodStatus.Ready : PlatformAuthMethodStatus.Attention,
                hasWebChatSession ? "Подключён" : "Не подключён")
            : null;

        return (apiMethod, webChatMethod);
    }

    internal void RefreshIfPlatform(StreamingPlatform platform) => RefreshIfPlatform(platform, dropDraft: null);

    private void RefreshIfPlatform(StreamingPlatform platform, GrantDraftKey? dropDraft)
    {
        if (dropDraft is { } keyToDrop)
        {
            _unsavedDrafts.Remove(keyToDrop);
        }

        if (SelectedPlatform == platform)
        {
            LoadInternal(dropDraft);
        }
    }

    private void CaptureUnsavedDrafts()
    {
        foreach (var card in Accounts)
        {
            foreach (var grant in card.Grants)
            {
                var key = new GrantDraftKey(grant.Platform, grant.Role, grant.ContextId);
                if (grant.HasManualEdits)
                {
                    _unsavedDrafts[key] = new(
                        grant.IsAccessTokenEdited ? grant.AccessTokenValue : null,
                        grant.IsRefreshTokenEdited ? grant.RefreshTokenValue : null,
                        grant.IsScopesEdited ? grant.ScopesText : null,
                        grant.AccessTokenEditBase,
                        grant.RefreshTokenEditBase);
                }
                else
                {
                    _unsavedDrafts.Remove(key);
                }
            }
        }
    }

    private void NotifyCountChanged()
    {
        OnPropertyChanged(nameof(AccountCount));
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasMultipleAccounts));
    }

    [RelayCommand]
    private void ToggleTechnicalMode() => IsTechnicalMode = !IsTechnicalMode;

    private bool CanStartAuthorization() => !IsAuthorizing && CanAuthorize;

    private bool CanCancelAuthorization() => IsAuthorizing;

    [RelayCommand(CanExecute = nameof(CanCancelAuthorization))]
    private void CancelAuthorization() => CancelActiveAuthorization(notice: "Вход отменён.");

    [RelayCommand(CanExecute = nameof(CanStartAuthorization))]
    private Task AuthorizeCombinedAsync() => AuthorizePlatformAsync(SelectedPlatform, combined: true, role: PlatformAuthRole.Bot, targetAccountId: null);

    [RelayCommand(CanExecute = nameof(CanStartAuthorization))]
    private Task AuthorizeBotAsync() => AuthorizePlatformAsync(SelectedPlatform, combined: false, role: PlatformAuthRole.Bot, targetAccountId: null);

    [RelayCommand(CanExecute = nameof(CanStartAuthorization))]
    private Task AuthorizeBroadcasterAsync() => AuthorizePlatformAsync(SelectedPlatform, combined: false, role: PlatformAuthRole.Broadcaster, targetAccountId: null);

    private Task AddRoleForAccountAsync(PlatformAccountCardViewModel card, PlatformAuthRole role) =>
        AuthorizePlatformAsync(card.Platform, combined: false, role: role, targetAccountId: card.AccountId);

    private Task ReauthorizeGrantAsync(PlatformAccountGrantViewModel grant) =>
        AuthorizePlatformAsync(grant.Platform, combined: false, role: grant.Role, targetAccountId: grant.AccountId, preferredContextId: grant.ContextId, customScopes: grant.GetRequestedScopes());

    private void CancelActiveAuthorization(string? notice, bool dispose = false)
    {
        var cts = _authorizationCts;
        _authorizationCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (dispose)
            {
                cts.Dispose();
            }
        }

        IsAuthorizing = false;
        if (notice is not null && !_disposed)
        {
            SetNotice(notice, StatusSeverity.Info);
        }
    }

    private async Task AuthorizePlatformAsync(
        StreamingPlatform platform,
        bool combined,
        PlatformAuthRole role,
        string? targetAccountId,
        string? preferredContextId = null,
        string[]? customScopes = null)
    {
        if (_disposed)
        {
            return;
        }

        if (IsAuthorizing)
        {
            SetNotice("Дождитесь завершения текущего входа.", StatusSeverity.Info);
            return;
        }

        if (_unsavedCredentialChecks.TryGetValue(platform, out var check) && check() is { } unsavedWarning)
        {
            SetNotice(unsavedWarning, StatusSeverity.Warning);
            return;
        }

        if (!_accountLogins.TryGetValue(platform, out var login))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _authorizationCts = cts;
        IsAuthorizing = true;
        SetNotice("Ожидаем вход на площадке…", StatusSeverity.Info);
        if (combined)
        {
            _logger?.CombinedAccountAuthorizationStarted(platform);
        }
        else
        {
            _logger?.ChannelAuthorizationStarted(platform, role);
        }

        string? authorizedAccountId = null;
        var succeeded = false;
        var persistenceConfirmed = false;
        try
        {
            var outcome = await AuthorizeWithAdapterAsync(login, combined, role, targetAccountId, preferredContextId, customScopes, cts.Token);
            if (cts.IsCancellationRequested || _disposed)
            {
                return;
            }

            succeeded = outcome.Succeeded;
            persistenceConfirmed = outcome.PersistenceConfirmed;
            authorizedAccountId = outcome.AccountId;
            if (succeeded)
            {
                RefreshIfPlatform(platform);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && SelectedPlatform == platform && ReferenceEquals(_authorizationCts, cts))
            {
                SetNotice("Вход отменён.", StatusSeverity.Info);
            }
        }
        catch (Exception exception)
        {
            if (!cts.IsCancellationRequested && !_disposed)
            {
                _logger?.ChannelAuthorizationFailed(platform, role, exception.GetType().Name);
                SetNotice($"Не удалось подключить аккаунт. {StreamingErrorMessages.SafeMessage(exception, platform, _platformRegistry)}", StatusSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_authorizationCts, cts))
            {
                _authorizationCts = null;
                IsAuthorizing = false;
            }

            cts.Dispose();
        }

        if (succeeded && !_disposed && !cts.IsCancellationRequested)
        {
            RaiseAccountsChanged(platform);
        }

        if (!succeeded || !persistenceConfirmed || _disposed || cts.IsCancellationRequested || !ConnectWebChatAfterLogin || !login.SupportsWebChatSignIn
            || SelectedPlatform != platform || string.IsNullOrWhiteSpace(authorizedAccountId))
        {
            return;
        }

        var card = Accounts.FirstOrDefault(c => string.Equals(c.AccountId, authorizedAccountId, StringComparison.Ordinal));
        if (card is { SupportsWebChat: true, HasWebChatSession: false })
        {
            await SignInWebChatCoreAsync(card, fromPostLogin: true);
        }
    }

    private async Task<(bool Succeeded, bool PersistenceConfirmed, string? AccountId)> AuthorizeWithAdapterAsync(
        IPlatformAccountLogin login,
        bool combined,
        PlatformAuthRole role,
        string? targetAccountId,
        string? preferredContextId,
        string[]? customScopes,
        CancellationToken cancellationToken)
    {
        var result = await login.AuthorizeAsync(new(
            combined ? PlatformAuthRoles.Active : [role],
            targetAccountId,
            preferredContextId,
            customScopes ?? [],
            UseSystemBrowser),
            cancellationToken);

        if (cancellationToken.IsCancellationRequested || _disposed)
        {
            return (false, false, null);
        }

        foreach (var grant in result.ChangedAuthorizations)
        {
            PublishAuthorizationRefreshed(login.Platform, grant.Role, grant.ContextId);
        }

        var accountId = result.ChangedAuthorizations
            .Select(static grant => grant.SubjectId)
            .FirstOrDefault(static id => !string.IsNullOrWhiteSpace(id));

        if (result.ChangedAuthorizations.Count > 0 && !result.ChangedAuthorizations.All(grant =>
            grant.SubjectId is not null && IsAuthorizationPersisted(login.Platform, grant.Role, grant.ContextId, grant.SubjectId)))
        {
            SetNotice("Не удалось подтвердить запись авторизации на диске.", StatusSeverity.Warning);
            return (true, false, accountId);
        }

        SetNotice(result.Message, result.Severity);
        return (result.ChangedAuthorizations.Count > 0, result.ChangedAuthorizations.Count > 0, accountId);
    }

    private Task SignInWebChatAsync(PlatformAccountCardViewModel card) =>
        SignInWebChatCoreAsync(card, fromPostLogin: false);

    private async Task SignInWebChatCoreAsync(PlatformAccountCardViewModel card, bool fromPostLogin)
    {
        if (!_accountLogins.TryGetValue(card.Platform, out var login) || !login.SupportsWebChatSignIn)
        {
            return;
        }

        var attempt = ++_webChatAttempt;
        bool IsCurrent() => !_disposed && attempt == _webChatAttempt && SelectedPlatform == card.Platform;

        PlatformWebChatSignInResult result;
        try
        {
            result = await login.SignInWebChatAsync(card.AccountId, card.DisplayName);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Ошибка открытия окна входа для чата в окне для {Platform} {AccountId}", card.Platform, card.AccountId);
            if (IsCurrent() && Accounts.Contains(card))
            {
                SetNotice(
                    fromPostLogin
                        ? $"Аккаунт «{card.DisplayName}» сохранён, но не удалось открыть окно для входа в чат."
                        : "Не удалось открыть окно входа для чата в окне.",
                    StatusSeverity.Warning);
            }

            return;
        }

        if (_disposed)
        {
            return;
        }

        var currentCard = IsCurrent() && Accounts.Contains(card);
        if (result.Outcome != PlatformWebChatLoginOutcome.Completed)
        {
            if (!currentCard)
            {
                return;
            }

            if (fromPostLogin)
            {
                if (result.Outcome == PlatformWebChatLoginOutcome.Canceled)
                {
                    SetNotice($"Аккаунт «{card.DisplayName}» сохранён. Вход для чата в окне можно выполнить позже в карточке аккаунта.", StatusSeverity.Info);
                }
                else if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    var severity = result.Severity == StatusSeverity.Error ? StatusSeverity.Warning : result.Severity;
                    SetNotice($"Аккаунт «{card.DisplayName}» сохранён, но вход для чата в окне не выполнен: {result.Message}", severity);
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.Message))
            {
                SetNotice(result.Message, result.Severity);
            }

            return;
        }

        PublishAccountRefreshed(card);
        RefreshIfPlatform(card.Platform);
        RaiseAccountsChanged(card.Platform);
        if (!currentCard || !IsCurrent())
        {
            return;
        }

        if (fromPostLogin && result.Persisted)
        {
            SetNotice($"Аккаунт «{card.DisplayName}» и вход для чата в окне подключены.", StatusSeverity.Success);
        }
        else if (!string.IsNullOrWhiteSpace(result.Message))
        {
            SetNotice(result.Message, result.Severity);
        }
    }

    private Task ResetWebChatAsync(PlatformAccountCardViewModel card)
    {
        if (!_accountDirectories.TryGetValue(card.Platform, out var directory) || !directory.SupportsChatBrowserProfile)
        {
            return Task.CompletedTask;
        }

        if (_dialogService is not null
            && !_dialogService.Confirm("Сброс веб-сессии",
                $"Отвязать браузерную сессию веб-чата для аккаунта «{card.DisplayName}»?"))
        {
            return Task.CompletedTask;
        }

        var existingProfiles = directory.ListAccounts()
            .FirstOrDefault(a => string.Equals(a.Key.AccountId, card.AccountId, StringComparison.Ordinal))
            ?.Authorizations
            .Select(static g => g.ChatBrowserProfile)
            .Where(static p => p is not null)
            .Distinct()
            .ToArray() ?? [];

        bool written;
        try
        {
            written = directory.SetChatBrowserProfile(card.AccountId, null);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Ошибка сброса веб-профиля чата для {Platform} {AccountId}", card.Platform, card.AccountId);
            written = false;
        }

        if (!written)
        {
            SetNotice("Не удалось сбросить веб-сессию: ошибка записи файла аккаунтов.", StatusSeverity.Error);
            return Task.CompletedTask;
        }

        foreach (var profile in existingProfiles)
        {
            TryDeleteWebViewProfileDirectory(profile!);
        }

        PublishAccountRefreshed(card);
        RefreshIfPlatform(card.Platform);
        RaiseAccountsChanged(card.Platform);
        SetNotice($"Веб-сессия для «{card.DisplayName}» сброшена.", StatusSeverity.Info);
        return Task.CompletedTask;
    }

    private static void TryDeleteWebViewProfileDirectory(PlatformChatBrowserProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.UserDataFolder) || string.IsNullOrWhiteSpace(profile.ProfileName))
        {
            return;
        }

        try
        {
            var profilePath = System.IO.Path.Combine(profile.UserDataFolder, "EBWebView", profile.ProfileName);
            if (System.IO.Directory.Exists(profilePath))
            {
                System.IO.Directory.Delete(profilePath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
        }
    }

    private void PublishAccountRefreshed(PlatformAccountCardViewModel card)
    {
        if (card.Grants.Count == 0)
        {
            PublishAuthorizationRefreshed(card.Platform, PlatformAuthRole.Bot, AuthContextIds.Default);
            return;
        }

        foreach (var grant in card.Grants)
        {
            PublishAuthorizationRefreshed(card.Platform, grant.Role, grant.ContextId);
        }
    }

    private Task SignOutAccountAsync(PlatformAccountCardViewModel card)
    {
        if (!_accountDirectories.TryGetValue(card.Platform, out var directory) || !directory.CanRemove)
        {
            return Task.CompletedTask;
        }

        var prompt = string.IsNullOrWhiteSpace(card.AssignedChannelsText) || card.AssignedChannelsText.StartsWith("Не назначен", StringComparison.Ordinal)
            ? $"Удалить токены и выйти из аккаунта «{card.DisplayName}»?"
            : $"Удалить токены и выйти из аккаунта «{card.DisplayName}»?\n\n{card.AssignedChannelsText}. После выхода на этих каналах нужно будет выбрать другой аккаунт или снять назначение.";

        if (_dialogService is not null && !_dialogService.Confirm("Выход из аккаунта", prompt))
        {
            return Task.CompletedTask;
        }

        if (!TryRemove(card.Platform, card.AccountId, null, () => directory.RemoveAccount(card.AccountId), out var removed))
        {
            return Task.CompletedTask;
        }

        CaptureUnsavedDrafts();
        foreach (var (role, contextId) in removed)
        {
            _unsavedDrafts.Remove(new(card.Platform, role, AuthContextIds.Normalize(contextId)));
            ResetAuthorization(card.Platform, role, contextId);
        }

        _logger?.PlatformAccountSignedOut(card.Platform, card.AccountId);
        LoadInternal(dropDraft: null, captureCurrentDrafts: false);
        RaiseAccountsChanged(card.Platform);
        SetNotice($"Аккаунт «{card.DisplayName}» удалён.", StatusSeverity.Info);
        return Task.CompletedTask;
    }

    private Task RemoveGrantRoleAsync(PlatformAccountGrantViewModel grant)
    {
        if (!_accountDirectories.TryGetValue(grant.Platform, out var directory) || !directory.CanRemove)
        {
            return Task.CompletedTask;
        }

        if (_dialogService is not null
            && !_dialogService.Confirm("Удаление роли аккаунта",
                $"Удалить права роли «{grant.RoleTitle}» у аккаунта «{grant.AccountDisplayName}»?"))
        {
            return Task.CompletedTask;
        }

        if (!TryRemove(grant.Platform, grant.AccountId, grant.Role,
                () => directory.RemoveAccountRole(grant.AccountId, grant.Role), out var removedContexts))
        {
            return Task.CompletedTask;
        }

        CaptureUnsavedDrafts();
        foreach (var contextId in removedContexts)
        {
            _unsavedDrafts.Remove(new(grant.Platform, grant.Role, AuthContextIds.Normalize(contextId)));
            ResetAuthorization(grant.Platform, grant.Role, contextId);
        }

        if (removedContexts.Count > 0)
        {
            _logger?.PlatformAccountRoleRemoved(grant.Platform, grant.Role, grant.AccountId);
            LoadInternal(dropDraft: null, captureCurrentDrafts: false);
            RaiseAccountsChanged(grant.Platform);
            SetNotice($"Роль «{grant.RoleTitle}» удалена у аккаунта «{grant.AccountDisplayName}».", StatusSeverity.Info);
        }

        return Task.CompletedTask;
    }

    private bool TryRemove<T>(StreamingPlatform platform, string accountId, PlatformAuthRole? role,
        Func<(IReadOnlyList<T> Removed, bool Written)> remove, out IReadOnlyList<T> removed)
    {
        Exception? failure = null;
        try
        {
            var result = remove();
            if (result.Written)
            {
                removed = result.Removed;
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure = exception;
        }

        removed = [];
        _logger?.PlatformAccountRemovalFailed(failure, platform, accountId, role);
        SetNotice(role.HasValue
            ? "Не удалось записать изменения. Роль сохранена. Повторите удаление."
            : "Не удалось записать изменения. Аккаунт сохранён. Повторите выход.", StatusSeverity.Error);
        return false;
    }

    private void ResetAuthorization(StreamingPlatform platform, PlatformAuthRole role, string contextId)
    {
        if (_authRegistry?.TryGet(platform, out var auth) == true)
        {
            auth.ResetRetryState(role, contextId);
        }
        else if (_accountLogins.TryGetValue(platform, out var login))
        {
            login.ResetRetryState(role, contextId);
        }

        PublishAuthorizationRefreshed(platform, role, contextId);
    }

    private Task ValidateGrantAsync(PlatformAccountGrantViewModel grant) =>
        ValidateGrantAsync(grant, CancellationToken.None);

    private async Task ValidateGrantAsync(PlatformAccountGrantViewModel grant, CancellationToken ct)
    {
        if (!_accountLogins.TryGetValue(grant.Platform, out var login) || !login.SupportsTokenValidation)
        {
            return;
        }

        var token = grant.AccessTokenValue.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            grant.SetActionStatus("Access Token не задан.", StatusSeverity.Warning);
            return;
        }

        grant.SetActionStatus("Проверка токена…", StatusSeverity.Info);
        try
        {
            var result = await login.ValidateTokenAsync(grant.Role, token, ct);
            if (token == grant.AccessTokenValue.Trim())
            {
                grant.SetActionStatus(result.Message, result.Severity);
            }
            else
            {
                grant.SetActionStatus("Токен изменился. Проверьте новое значение.", StatusSeverity.Info);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            grant.SetActionStatus("Проверка отменена.", StatusSeverity.Info);
            throw;
        }
    }

    private async Task RefreshGrantAsync(PlatformAccountGrantViewModel grant)
    {
        if (!_accountLogins.TryGetValue(grant.Platform, out var login))
        {
            return;
        }

        if (grant.IsRefreshTokenEdited)
        {
            grant.SetActionStatus("Сначала сохраните изменённый Refresh Token, затем нажмите «Обновить».", StatusSeverity.Warning);
            return;
        }

        var refreshToken = grant.RefreshTokenValue.Trim();
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            grant.SetActionStatus("Refresh Token отсутствует – пройдите вход заново.", StatusSeverity.Warning);
            return;
        }

        grant.SetActionStatus("Обновление токена…", StatusSeverity.Info);
        var result = await login.RefreshTokenAsync(grant.Role, grant.ContextId, refreshToken, CancellationToken.None);
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded)
        {
            if (SelectedPlatform != grant.Platform)
            {
                _refreshNotices[grant.Platform] = (result.Message, result.Severity);
            }
            else
            {
                grant.SetActionStatus(result.Message, result.Severity);
            }
            return;
        }

        var refreshedAt = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), TimeZoneInfo.Local)
            .ToString("dd.MM.yyyy HH:mm:ss", UiCulture.Russian);
        var currentGrant = FindUiGrant(grant.Platform, grant.AccountId, grant.Role, grant.ContextId);
        RefreshIfPlatform(grant.Platform);
        RaiseAccountsChanged(grant.Platform);
        if (grant.SaveWhenIdle && SelectedPlatform == grant.Platform && HasPendingManualEdits)
        {
            ScheduleManualEditSave();
        }

        if (_disposed)
        {
            return;
        }

        var notice = !result.Persisted
            ? ($"Не удалось записать новый токен для роли «{grant.RoleTitle}» аккаунта «{grant.AccountDisplayName}». Повторите обновление.", StatusSeverity.Warning)
            : IsAuthorizationPersisted(grant.Platform, grant.Role, grant.ContextId, grant.AccountId)
                ? ($"Токен ({grant.RoleTitle}, «{grant.AccountDisplayName}») обновлён ({refreshedAt}). Запись проверена.", StatusSeverity.Success)
                : ("Токен обновлён, но подтвердить запись на диске не удалось.", StatusSeverity.Warning);
        if (SelectedPlatform != grant.Platform)
        {
            _refreshNotices[grant.Platform] = notice;
        }
        else if (ReferenceEquals(currentGrant, grant))
        {
            SetNotice(notice.Item1, notice.Item2);
        }
    }

    private Task SaveManualGrantEditsAsync(PlatformAccountGrantViewModel grant)
    {
        if (!_accountLogins.TryGetValue(grant.Platform, out var login))
        {
            return Task.CompletedTask;
        }

        var result = TryWriteManualEdits(login, grant.Role, grant.ContextId, new(
            grant.IsAccessTokenEdited,
            grant.AccessTokenValue,
            grant.AccessTokenEditBase,
            grant.IsRefreshTokenEdited,
            grant.RefreshTokenValue,
            grant.RefreshTokenEditBase,
            grant.IsScopesEdited,
            grant.ScopesText));

        if (result is null)
        {
            return Task.CompletedTask;
        }

        RefreshIfPlatform(grant.Platform, dropDraft: result.Applied && !result.Conflict
            ? new(grant.Platform, grant.Role, grant.ContextId)
            : null);
        if (result.Conflict || !result.Applied)
        {
            SetNotice(result.Message, result.Severity);
            return Task.CompletedTask;
        }

        AccountsChanged?.Invoke(this, grant.Platform);
        AccountStateChanged?.Invoke(grant.Platform);
        if (IsAuthorizationPersisted(grant.Platform, grant.Role, grant.ContextId, grant.AccountId))
        {
            SetNotice($"Правки токена ({grant.RoleTitle}, «{grant.AccountDisplayName}») сохранены. Запись проверена.", StatusSeverity.Success);
        }
        else
        {
            SetNotice("Не удалось подтвердить запись правок на диске.", StatusSeverity.Warning);
        }

        return Task.CompletedTask;
    }

    private PlatformManualEditResult? TryWriteManualEdits(
        IPlatformAccountLogin login, PlatformAuthRole role, string contextId, PlatformManualTokenEdits edits)
    {
        PlatformManualEditResult? result;
        try
        {
            result = login.SaveManualEdits(role, contextId, edits);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            result = null;
        }

        if (result is { Applied: false } or { Written: true })
        {
            return result;
        }

        SetNotice(ManualWriteFailedNotice, StatusSeverity.Warning);
        return null;
    }

    private bool IsAuthorizationPersisted(StreamingPlatform platform, PlatformAuthRole role, string contextId, string accountId) =>
        _accountDirectories.GetValueOrDefault(platform)?.VerifyPersistedAuthorization(role, contextId, accountId) == true;

    private (IReadOnlyList<PlatformAccountGrantViewModel> Grants, DateTimeOffset? EarliestRefreshExpiry) BuildGrantViewModels(
        StreamingPlatform platform,
        PlatformAccount account,
        IReadOnlyList<ChannelCatalogEntry> channels,
        DateTimeOffset now,
        bool canAuthorize,
        IPlatformAccountLogin? login)
    {
        var directory = _accountDirectories[platform];
        var grants = new List<PlatformAccountGrantViewModel>();
        DateTimeOffset? earliestRefreshExpiry = null;
        foreach (var role in PlatformAuthRoles.Active)
        {
            var roleAuthorizations = account.Authorizations
                .Where(a => a.Role == role)
                .OrderByDescending(static a => a.HasToken)
                .ThenBy(static a => a.IsDefault)
                .ToArray();
            var summary = roleAuthorizations.FirstOrDefault();
            if (summary is null)
            {
                continue;
            }

            if (directory.LoadAuthorization(role, summary.ContextId) is { } settings)
            {
                if (settings is YouTubeAccountSettings { RefreshTokenExpiresAtUtc: { } refreshExpiry } yt
                    && !string.IsNullOrWhiteSpace(yt.RefreshToken)
                    && (earliestRefreshExpiry is null || refreshExpiry < earliestRefreshExpiry))
                {
                    earliestRefreshExpiry = refreshExpiry;
                }

                grants.Add(BuildGrantViewModel(platform, account.Key.AccountId, account.DisplayName, role, summary.ContextId,
                    summary.IsDefault, settings, now, canAuthorize, directory.GetPermissions(role), channels, login));
            }
        }

        return (grants, earliestRefreshExpiry);
    }

    private static string? FormatTestingOAuthNotice(DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        if (expiresAt is not { } expiry)
        {
            return null;
        }

        var localText = TimeZoneInfo.ConvertTime(expiry, TimeZoneInfo.Local).ToString("dd.MM.yyyy HH:mm", UiCulture.Russian);
        var remaining = expiry - now;
        if (remaining <= TimeSpan.Zero)
        {
            return $"Срок refresh-токена Testing OAuth истёк {localText} – переведите проект Google Cloud в «In production» и переавторизуйтесь.";
        }

        var remainingText = remaining.Days >= 1
            ? remaining.Hours > 0
                ? $"{remaining.Days} дн. {remaining.Hours} ч."
                : $"{remaining.Days} дн."
            : $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalHours))} ч.";
        return $"Refresh-токен в режиме Testing действует до {localText} (осталось {remainingText}) – переведите проект Google Cloud в «In production» и переавторизуйтесь.";
    }

    private PlatformAccountGrantViewModel BuildGrantViewModel(
        StreamingPlatform platform,
        string accountId,
        string accountDisplayName,
        PlatformAuthRole role,
        string contextId,
        bool isDefault,
        IRoleAccountSettings settings,
        DateTimeOffset now,
        bool canAuthorize,
        IReadOnlyList<PlatformAccountOperation> permissions,
        IReadOnlyList<ChannelCatalogEntry> channels,
        IPlatformAccountLogin? login)
    {
        var hasAccess = !string.IsNullOrWhiteSpace(settings.AccessToken);
        var hasRefresh = !string.IsNullOrWhiteSpace(settings.RefreshToken);
        var storedScopes = settings.StoredScopes;
        var expectedScopes = settings.Scopes;
        var scopeMismatch = login is not null
            ? login.TryEvaluateScopeMismatch(role, expectedScopes, storedScopes, out expectedScopes)
            : storedScopes.Length > 0 && !new HashSet<string>(storedScopes, StringComparer.Ordinal).SetEquals(expectedScopes);

        var (statusText, severity) = DescribeTokenStatus(hasAccess, hasRefresh, scopeMismatch, settings.AccessTokenExpiresAt, now);
        var expiryText = settings.AccessTokenExpiresAt is { } expiresAt
            ? TimeZoneInfo.ConvertTime(expiresAt, TimeZoneInfo.Local).ToString("dd.MM.yyyy HH:mm", UiCulture.Russian)
            : "неизвестно";

        var vm = new PlatformAccountGrantViewModel(
            platform,
            accountId,
            accountDisplayName,
            role,
            contextId,
            isDefault,
            accessToken: settings.AccessToken,
            refreshToken: settings.RefreshToken,
            expectedScopes: expectedScopes,
            storedScopes: storedScopes,
            hasScopeMismatch: scopeMismatch,
            tokenStatusText: statusText,
            tokenStatusSeverity: severity,
            tokenExpiryText: expiryText,
            canAuthorize: canAuthorize,
            login: login,
            reauthorizeAsync: ReauthorizeGrantAsync,
            refreshAsync: RefreshGrantAsync,
            validateAsync: ValidateGrantAsync,
            saveManualEditsAsync: SaveManualGrantEditsAsync,
            removeRoleAsync: RemoveGrantRoleAsync)
        {
            CanRemove = _accountDirectories[platform].CanRemove,
            Permissions = DescribePermissions(login, permissions, channels, accountId, role, contextId, storedScopes,
                hasAccess, hasRefresh, scopeMismatch, settings.AccessTokenExpiresAt, now),
        };

        if (_unsavedDrafts.TryGetValue(new(platform, role, AuthContextIds.Normalize(contextId)), out var draft))
        {
            vm.ApplyDraft(draft.AccessToken, draft.RefreshToken, draft.ScopesText,
                draft.InitialAccessToken, draft.InitialRefreshToken);
        }

        vm.PropertyChanged += OnGrantPropertyChanged;
        return vm;
    }

    private static IReadOnlyList<AccountPermissionStatus> DescribePermissions(
        IPlatformAccountLogin? login,
        IReadOnlyList<PlatformAccountOperation> permissions,
        IReadOnlyList<ChannelCatalogEntry> channels,
        string accountId,
        PlatformAuthRole role,
        string contextId,
        string[] scopes,
        bool hasAccess,
        bool hasRefresh,
        bool scopeMismatch,
        DateTimeOffset? expiresAt,
        DateTimeOffset now)
    {
        var assignedChannels = channels
            .Select(channel => (Channel: channel, Assignment: channel.GetAccountAssignment(role)))
            .Where(value => value.Assignment is { } assignment
                && string.Equals(assignment.Account.AccountId, accountId, StringComparison.Ordinal)
                && string.Equals(assignment.ContextId, contextId, StringComparison.Ordinal))
            .ToArray();
        var granted = scopes.ToHashSet(StringComparer.Ordinal);
        var treatMismatchAsSessionFailure = scopeMismatch
            && (login?.ShouldTreatScopeMismatchAsSessionFailure(role, granted) ?? true);
        var sessionStatus = treatMismatchAsSessionFailure || (!hasRefresh && (!hasAccess || expiresAt <= now))
            ? ("Нужен вход", StatusSeverity.Warning)
            : !hasAccess || expiresAt <= now
                ? ("Токен нужно обновить", StatusSeverity.Info)
                : ((string?)null, StatusSeverity.None);
        var result = new List<AccountPermissionStatus>();
        foreach (var permission in permissions)
        {
            var (message, severity) = sessionStatus;
            if (message is null && permission.RequiredScopes.Length > 0)
            {
                if (granted.Count == 0)
                {
                    (message, severity) = ("Выданные права не подтверждены", StatusSeverity.Info);
                }
                else if (!permission.RequiredScopes.All(required => login?.IsScopeSatisfied(granted, required) ?? granted.Contains(required)))
                {
                    (message, severity) = ("Не хватает прав", StatusSeverity.Warning);
                }
            }

            if (message is not null || !permission.IsChannelScoped)
            {
                result.Add(new(permission.Name, message ?? "Право выдано", message is null ? StatusSeverity.Success : severity));
            }
            else if (assignedChannels.Length == 0)
            {
                result.Add(new(permission.Name, "Назначьте аккаунт на канал", StatusSeverity.Info));
            }
            else
            {
                foreach (var (channel, assignment) in assignedChannels)
                {
                    var channelName = string.IsNullOrWhiteSpace(channel.DisplayName) ? channel.ChannelId : channel.DisplayName;
                    result.Add(new($"{permission.Name} · {channelName}",
                        assignment!.IsVerified ? "Право выдано · канал проверен" : "Доступ к каналу не проверен",
                        assignment.IsVerified ? StatusSeverity.Success : StatusSeverity.Info));
                }
            }
        }

        return result;
    }

    private static (string Text, StatusSeverity Severity) DescribeTokenStatus(
        bool hasAccess,
        bool hasRefresh,
        bool scopeMismatch,
        DateTimeOffset? expiresAt,
        DateTimeOffset now)
    {
        if (!hasAccess && !hasRefresh)
        {
            return ("Нужно войти заново", StatusSeverity.Warning);
        }

        if (scopeMismatch)
        {
            return ("Права изменились – требуется переавторизация", StatusSeverity.Warning);
        }

        if (hasAccess && expiresAt is { } expiry)
        {
            if (expiry > now)
            {
                var local = TimeZoneInfo.ConvertTime(expiry, TimeZoneInfo.Local).ToString("dd.MM HH:mm", UiCulture.Russian);
                return ($"Активен до {local}", StatusSeverity.Success);
            }

            return hasRefresh
                ? ("Истёк – обновится автоматически", StatusSeverity.Info)
                : ("Истёк – требуется повторный вход", StatusSeverity.Warning);
        }

        if (hasAccess)
        {
            return (hasRefresh ? "Авторизован (есть refresh-токен)" : "Авторизован", StatusSeverity.Success);
        }

        return ("Обновится автоматически по refresh-токену", StatusSeverity.Info);
    }

    private static string BuildAssignedChannelsSummary(string accountId, IReadOnlyList<ChannelCatalogEntry> channels)
    {
        List<string> usages = [];
        foreach (var channel in channels)
        {
            var isBot = string.Equals(channel.GetAccountAssignment(PlatformAuthRole.Bot)?.Account.AccountId, accountId, StringComparison.Ordinal);
            var isBroadcaster = string.Equals(channel.GetAccountAssignment(PlatformAuthRole.Broadcaster)?.Account.AccountId, accountId, StringComparison.Ordinal);
            var name = string.IsNullOrWhiteSpace(channel.DisplayName) ? channel.ChannelId : channel.DisplayName;
            if (isBot && isBroadcaster)
            {
                usages.Add($"{name} (Бот, Стример)");
            }
            else if (isBot)
            {
                usages.Add($"{name} (Бот)");
            }
            else if (isBroadcaster)
            {
                usages.Add($"{name} (Стример)");
            }
        }

        return usages.Count == 0
            ? "Не назначен ни на один канал"
            : $"Назначен: {string.Join(", ", usages)}";
    }

    private void RaiseAccountsChanged(StreamingPlatform platform)
    {
        AccountsChanged?.Invoke(this, platform);
        AccountStateChanged?.Invoke(platform);
    }

    private void UnsubscribeAllGrants()
    {
        foreach (var card in Accounts)
        {
            foreach (var grant in card.Grants)
            {
                grant.PropertyChanged -= OnGrantPropertyChanged;
            }
        }
    }

    private void OnGrantPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || sender is not PlatformAccountGrantViewModel grant)
        {
            return;
        }

        if (e.PropertyName == nameof(PlatformAccountGrantViewModel.IsWorking) && !grant.IsWorking && grant.SaveWhenIdle)
        {
            grant.SaveWhenIdle = false;
            if (grant.HasManualEdits)
            {
                ScheduleManualEditSave();
            }
            return;
        }

        if (e.PropertyName is not (nameof(PlatformAccountGrantViewModel.AccessTokenValue)
            or nameof(PlatformAccountGrantViewModel.RefreshTokenValue)
            or nameof(PlatformAccountGrantViewModel.ScopesText)))
        {
            return;
        }

        OnPropertyChanged(nameof(HasPendingManualEdits));
        var key = new GrantDraftKey(grant.Platform, grant.Role, AuthContextIds.Normalize(grant.ContextId));
        if (!grant.HasManualEdits)
        {
            _unsavedDrafts.Remove(key);
            if (!HasPendingManualEdits)
            {
                StopManualEditDebounce();
            }
            return;
        }

        ScheduleManualEditSave();
    }

    private void ScheduleManualEditSave()
    {
        if (_disposed)
        {
            return;
        }

        StopManualEditDebounce();
        if (_manualEditDebounceDelay <= TimeSpan.Zero)
        {
            _ = UiAsync.RunGuardedAsync(FlushManualEditsAsync, exception => _logger?.LogWarning(exception, "Ошибка автосохранения ручных правок токена"));
            return;
        }

        if (_manualEditTimer is not null)
        {
            _manualEditTimer.Start();
            return;
        }

        var cts = new CancellationTokenSource();
        _manualEditDelayCts = cts;
        _ = UiAsync.RunGuardedAsync(async () =>
        {
            await Task.Delay(_manualEditDebounceDelay, _timeProvider, cts.Token);
            if (!cts.IsCancellationRequested && !_disposed)
            {
                await FlushManualEditsAsync();
            }
        }, exception => _logger?.LogWarning(exception, "Ошибка автосохранения ручных правок токена"));
    }

    private void StopManualEditDebounce()
    {
        _manualEditTimer?.Stop();
        var cts = _manualEditDelayCts;
        _manualEditDelayCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    public async Task FlushManualEditsAsync()
    {
        StopManualEditDebounce();
        if (_disposed)
        {
            return;
        }

        var dirtyGrants = Accounts
            .SelectMany(static card => card.Grants)
            .Where(static grant => grant.HasManualEdits)
            .ToArray();

        foreach (var grant in dirtyGrants)
        {
            if (grant.IsWorking)
            {
                grant.SaveWhenIdle = true;
                continue;
            }

            if (!IsManualGrantEditValid(grant, out var validationError))
            {
                if (!string.IsNullOrWhiteSpace(validationError))
                {
                    grant.SetActionStatus(validationError, StatusSeverity.Warning);
                }
                continue;
            }

            await SaveManualGrantEditsAsync(grant);
        }

        foreach (var (key, draft) in _unsavedDrafts.ToArray())
        {
            if (Accounts.Any(card => card.Platform == key.Platform
                && card.Grants.Any(g => g.Role == key.Role && string.Equals(AuthContextIds.Normalize(g.ContextId), key.ContextId, StringComparison.Ordinal))))
            {
                continue;
            }

            if (!_accountLogins.TryGetValue(key.Platform, out var login)
                || !_accountDirectories.TryGetValue(key.Platform, out var directory)
                || directory.LoadAuthorization(key.Role, key.ContextId) is null)
            {
                _unsavedDrafts.Remove(key);
                continue;
            }

            var accessEdited = draft.AccessToken is not null;
            var refreshEdited = draft.RefreshToken is not null;
            var scopesEdited = draft.ScopesText is not null && login.SupportsEditableScopes;

            if (accessEdited && string.IsNullOrWhiteSpace(draft.AccessToken))
            {
                continue;
            }

            if (scopesEdited && ParseScopesText(draft.ScopesText!).Length == 0)
            {
                continue;
            }

            var result = TryWriteManualEdits(login, key.Role, key.ContextId, new(
                accessEdited,
                draft.AccessToken ?? string.Empty,
                draft.InitialAccessToken,
                refreshEdited,
                draft.RefreshToken ?? string.Empty,
                draft.InitialRefreshToken,
                scopesEdited,
                draft.ScopesText ?? string.Empty));

            if (result is null)
            {
                continue;
            }

            if (result.Applied || !result.Conflict)
            {
                _unsavedDrafts.Remove(key);
            }

            if (result.Applied)
            {
                RaiseAccountsChanged(key.Platform);
            }
        }

        if (!HasPendingManualEdits && StatusNotice == ManualWriteFailedNotice)
        {
            StatusNotice = null;
        }

        OnPropertyChanged(nameof(HasPendingManualEdits));
    }

    private static bool IsManualGrantEditValid(PlatformAccountGrantViewModel grant, out string? errorMessage)
    {
        if (grant.IsAccessTokenEdited && string.IsNullOrWhiteSpace(grant.AccessTokenValue))
        {
            errorMessage = "Access Token не может быть пустым – не сохранено.";
            return false;
        }

        if (grant.IsScopesEdited && grant.SupportsEditableScopes && ParseScopesText(grant.ScopesText).Length == 0)
        {
            errorMessage = "Укажите хотя бы одно право (scope) – не сохранено.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    private static string[] ParseScopesText(string text) =>
        text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public string BuildCheckFingerprint(StreamingPlatform platform)
    {
        if (!_accountDirectories.TryGetValue(platform, out var directory))
        {
            return $"{platform}:unsupported";
        }

        var builder = new StringBuilder();
        var now = _timeProvider.GetUtcNow();
        builder.Append(platform).Append('|');
        builder.Append(GetStep1DependencyNotice(platform) ?? string.Empty).Append('|');

        var accounts = directory.ListAccounts()
            .OrderBy(static a => a.Key.AccountId, StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            builder.Append(account.Key.AccountId).Append(':').Append(account.DisplayName).Append(';');
            var auths = account.Authorizations
                .OrderBy(static a => (int)a.Role)
                .ThenBy(static a => a.ContextId, StringComparer.Ordinal);
            foreach (var auth in auths)
            {
                builder.Append((int)auth.Role).Append(':')
                    .Append(auth.ContextId).Append(':')
                    .Append(auth.ChatBrowserProfile?.ProfileName ?? string.Empty).Append(':');
                if (directory.LoadAuthorization(auth.Role, auth.ContextId) is { } settings)
                {
                    builder.Append(settings.AccessToken ?? string.Empty).Append(':')
                        .Append(settings.RefreshToken ?? string.Empty).Append(':')
                        .Append(settings.AccessTokenExpiresAt?.UtcTicks ?? 0).Append(':')
                        .Append(settings.AccessTokenExpiresAt <= now).Append(':')
                        .Append(string.Join(",", settings.StoredScopes.OrderBy(static s => s, StringComparer.Ordinal))).Append(':')
                        .Append(string.Join(",", settings.Scopes.OrderBy(static s => s, StringComparer.Ordinal))).Append(':');
                    if (settings is YouTubeAccountSettings yt)
                    {
                        builder.Append(yt.ChannelId ?? string.Empty).Append(':')
                            .Append(yt.RefreshTokenExpiresAtUtc?.UtcTicks ?? 0).Append(':')
                            .Append(yt.RefreshTokenExpiresAtUtc <= now);
                    }
                }
                builder.Append(';');
            }
        }

        foreach (var draft in _unsavedDrafts.Where(d => d.Key.Platform == platform).OrderBy(d => d.Key.ContextId, StringComparer.Ordinal))
        {
            builder.Append("draft:").Append((int)draft.Key.Role).Append(':').Append(draft.Key.ContextId).Append(';');
        }

        if (SelectedPlatform == platform)
        {
            foreach (var grant in Accounts.SelectMany(static c => c.Grants).Where(static g => g.HasManualEdits))
            {
                builder.Append("edit:").Append((int)grant.Role).Append(':').Append(grant.ContextId).Append(';');
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash);
    }

    public async Task<MultistreamStepCheckState> CheckPlatformAccountsAsync(
        StreamingPlatform platform,
        bool forceFullCheck,
        bool refreshAll = false,
        Action<int, int, string>? reportProgress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var checkedAt = _timeProvider.GetUtcNow();
        if (!_accountDirectories.TryGetValue(platform, out var directory))
        {
            return MultistreamStepCheckState.Neutral("Площадка не поддерживает управление аккаунтами.", checkedAt: checkedAt);
        }

        var platformAccounts = directory.ListAccounts();
        if (platformAccounts.Count == 0)
        {
            return MultistreamStepCheckState.Neutral(
                "Аккаунты не подключены",
                "Войдите в аккаунт бота и при необходимости стримера.",
                checkedAt);
        }

        var login = _accountLogins.GetValueOrDefault(platform);
        var errors = new List<string>();
        var warnings = new List<string>();
        var optionalNotes = new List<string>();
        var readyRoles = 0;
        var notices = new List<(string AccountId, PlatformAuthRole Role, string ContextId, string Text, StatusSeverity Severity)>();
        var hasBotRole = false;
        var reload = false;
        var total = platformAccounts.Sum(account => account.Authorizations.Count);
        var started = 0;

        foreach (var account in platformAccounts)
        {
            foreach (var auth in account.Authorizations)
            {
                ct.ThrowIfCancellationRequested();
                var roleTitle = PlatformAuthRoles.Describe(auth.Role);
                var roleLabel = $"{roleTitle} («{account.DisplayName}»)";
                reportProgress?.Invoke(started++, total, $"Проверяем роль «{roleTitle}» · {account.DisplayName}");
                if (auth.Role == PlatformAuthRole.Bot)
                {
                    hasBotRole = true;
                }

                var settings = directory.LoadAuthorization(auth.Role, auth.ContextId);
                if (settings is null)
                {
                    continue;
                }

                var uiGrant = FindUiGrant(platform, account.Key.AccountId, auth.Role, auth.ContextId);
                var accessToken = settings.AccessToken?.Trim() ?? string.Empty;
                var accessExpired = settings.AccessTokenExpiresAt <= checkedAt;
                var refreshToken = settings.RefreshToken?.Trim() ?? string.Empty;
                var refreshExpired = refreshToken.Length > 0
                    && settings is YouTubeAccountSettings { RefreshTokenExpiresAtUtc: { } ytRefreshExpiry }
                    && ytRefreshExpiry <= checkedAt;

                if (refreshExpired)
                {
                    errors.Add($"{roleLabel}: срок refresh-токена Testing OAuth истёк – переведите проект Google Cloud в «In production» и переавторизуйтесь.");
                }

                var expectedAccountId = settings switch
                {
                    TwitchAccountSettings twitch when !string.IsNullOrWhiteSpace(twitch.UserId) => twitch.UserId.Trim(),
                    YouTubeAccountSettings youtube when !string.IsNullOrWhiteSpace(youtube.ChannelId) => youtube.ChannelId.Trim(),
                    _ => null,
                };

                PlatformTokenValidationResult? validation = null;
                var resolveIdentity = forceFullCheck
                    || (settings is YouTubeAccountSettings yt && string.IsNullOrWhiteSpace(yt.ChannelId));
                if (!refreshAll && !accessExpired && accessToken.Length > 0 && login is { SupportsTokenValidation: true })
                {
                    validation = await login.ValidateTokenAsync(auth.Role, accessToken, resolveIdentity, ct);
                    ct.ThrowIfCancellationRequested();
                }

                string? refreshWarning = null;
                if ((refreshAll || accessExpired || accessToken.Length == 0 || validation?.IsRejected == true)
                    && refreshToken.Length > 0 && !refreshExpired && login is not null)
                {
                    if (uiGrant is { HasManualEdits: true } or { IsWorking: true })
                    {
                        refreshWarning = "Завершите правку или действие для этой роли, затем повторите обновление.";
                    }
                    else
                    {
                        reportProgress?.Invoke(started - 1, total, $"Обновляем вход для роли «{roleTitle}» · {account.DisplayName}");
                        var result = await login.RefreshTokenAsync(auth.Role, auth.ContextId, refreshToken, ct);
                        ct.ThrowIfCancellationRequested();
                        reload = true;
                        settings = directory.LoadAuthorization(auth.Role, auth.ContextId) ?? settings;
                        var currentToken = settings.AccessToken?.Trim() ?? string.Empty;
                        if (!result.Succeeded)
                        {
                            refreshWarning = string.IsNullOrWhiteSpace(settings.RefreshToken)
                                ? "Срок входа истёк или доступ отозван. Войдите заново."
                                : result.Message;
                        }
                        else if (!result.Persisted)
                        {
                            refreshWarning = "Обновление не удалось сохранить. Повторите попытку.";
                        }

                        if (result.Succeeded || !string.Equals(accessToken, currentToken, StringComparison.Ordinal))
                        {
                            accessToken = currentToken;
                            validation = null;
                        }
                    }
                }

                var tokenValid = true;
                var notice = (Text: "Вход сохранён.", Severity: StatusSeverity.Success);
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    tokenValid = false;
                    notice = (refreshWarning ?? "Нет действующего входа. Войдите в аккаунт заново.", StatusSeverity.Error);
                    errors.Add($"{roleLabel}: {notice.Text}");
                }
                else if (login is { SupportsTokenValidation: true })
                {
                    validation ??= await login.ValidateTokenAsync(auth.Role, accessToken, resolveIdentity, ct);
                    ct.ThrowIfCancellationRequested();
                    notice = (validation.Message, validation.Severity);

                    if (!validation.IsValid)
                    {
                        tokenValid = false;
                        if (validation.IsRejected)
                        {
                            notice = (refreshWarning ?? "Срок входа истёк. Войдите в аккаунт заново.", StatusSeverity.Error);
                            errors.Add($"{roleLabel}: {notice.Text}");
                        }
                        else
                        {
                            warnings.Add($"{roleLabel}: {notice.Text}");
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(validation.ResolvedAccountId)
                        && expectedAccountId is not null
                        && !string.Equals(expectedAccountId, validation.ResolvedAccountId.Trim(), StringComparison.Ordinal))
                    {
                        tokenValid = false;
                        var resolvedLabel = !string.IsNullOrWhiteSpace(validation.ResolvedAccountName)
                            ? $"«{validation.ResolvedAccountName}» ({validation.ResolvedAccountId})"
                            : validation.ResolvedAccountId;
                        notice = ($"Токен принадлежит другому аккаунту ({resolvedLabel}).", StatusSeverity.Error);
                        errors.Add($"{roleLabel}: токен принадлежит другому аккаунту ({resolvedLabel}) – укажите токен этого аккаунта или войдите заново.");
                    }
                }

                if (tokenValid && refreshWarning is not null)
                {
                    notice = (refreshWarning, StatusSeverity.Warning);
                    warnings.Add($"{roleLabel}: {notice.Text}");
                }

                notices.Add((account.Key.AccountId, auth.Role, auth.ContextId, notice.Text, notice.Severity));
                var grantedScopes = validation?.GrantedScopes ?? settings.StoredScopes;
                var roleErrorsBefore = errors.Count;
                var roleWarningsBefore = warnings.Count;
                EvaluateRoleScopes(login, auth.Role, roleLabel, grantedScopes, errors, warnings, optionalNotes);

                if (tokenValid && refreshWarning is null && !refreshExpired
                    && errors.Count == roleErrorsBefore && warnings.Count == roleWarningsBefore)
                {
                    readyRoles++;
                }
            }
        }

        if (reload)
        {
            RefreshIfPlatform(platform);
            RaiseAccountsChanged(platform);
        }

        foreach (var notice in notices)
        {
            FindUiGrant(platform, notice.AccountId, notice.Role, notice.ContextId)?.SetActionStatus(notice.Text, notice.Severity);
        }

        if (!hasBotRole)
        {
            warnings.Add("Роль «Бот» не подключена – без неё бот не сможет читать и отправлять сообщения в чат.");
        }

        var detailParts = new List<string>();
        if (readyRoles > 0)
        {
            detailParts.Add($"Подключены: {readyRoles} из {total}.");
        }

        detailParts.AddRange(errors);
        detailParts.AddRange(warnings);
        detailParts.AddRange(optionalNotes);
        var details = detailParts.Count > 0 ? string.Join("\n", detailParts.Distinct(StringComparer.Ordinal)) : null;

        if (errors.Count > 0)
        {
            return MultistreamStepCheckState.Error("Требуется внимание к аккаунтам", details, checkedAt);
        }

        if (warnings.Count > 0)
        {
            return MultistreamStepCheckState.Warning("Проверка аккаунтов завершена с предупреждениями", details, checkedAt);
        }

        return MultistreamStepCheckState.Ready("Все аккаунты подключены и проверены", details, checkedAt);
    }

    private PlatformAccountGrantViewModel? FindUiGrant(
        StreamingPlatform platform,
        string accountId,
        PlatformAuthRole role,
        string contextId)
    {
        if (SelectedPlatform != platform)
        {
            return null;
        }

        var normalizedContext = AuthContextIds.Normalize(contextId);
        return Accounts
            .FirstOrDefault(card => card.Platform == platform && string.Equals(card.AccountId, accountId, StringComparison.Ordinal))
            ?.Grants
            .FirstOrDefault(grant => grant.Role == role
                && string.Equals(AuthContextIds.Normalize(grant.ContextId), normalizedContext, StringComparison.Ordinal));
    }

    private static void EvaluateRoleScopes(
        IPlatformAccountLogin? login,
        PlatformAuthRole role,
        string roleLabel,
        IReadOnlyList<string> grantedScopes,
        List<string> errors,
        List<string> warnings,
        List<string> optionalNotes)
    {
        var grantedSet = grantedScopes.ToHashSet(StringComparer.Ordinal);
        if (grantedSet.Count == 0)
        {
            warnings.Add($"{roleLabel}: выданные права не подтверждены.");
            return;
        }

        var assessment = login?.EvaluateRoleScopes(role, grantedSet);
        if (assessment?.Error is { } error)
        {
            errors.Add($"{roleLabel}: {error}");
        }

        if (assessment?.Warning is { } warning)
        {
            warnings.Add($"{roleLabel}: {warning}");
        }

        if (assessment?.Note is { } note)
        {
            optionalNotes.Add($"{roleLabel}: {note}");
        }
    }

    private void PublishAuthorizationRefreshed(StreamingPlatform platform, PlatformAuthRole role, string contextId)
    {
        if (_eventBus is not null)
        {
            _ = _eventBus.PublishAsync(new PlatformAuthorizationRefreshed(platform, role, AuthContextIds.Normalize(contextId)), CancellationToken.None);
        }
    }

    private void SetNotice(string message, StatusSeverity severity)
    {
        StatusNoticeSeverity = severity;
        StatusNotice = message;
    }

    private readonly record struct GrantDraftKey(StreamingPlatform Platform, PlatformAuthRole Role, string ContextId);

    private readonly record struct GrantDraft(
        string? AccessToken,
        string? RefreshToken,
        string? ScopesText,
        string InitialAccessToken = "",
        string InitialRefreshToken = "");
}

public sealed partial class PlatformAccountCardViewModel : ObservableObject
{
    private readonly Func<PlatformAccountCardViewModel, PlatformAuthRole, Task> _addRole;
    private readonly Func<PlatformAccountCardViewModel, Task> _signOut;
    private readonly Func<PlatformAccountCardViewModel, Task> _signInWebChat;
    private readonly Func<PlatformAccountCardViewModel, Task> _resetWebChat;

    public PlatformAccountCardViewModel(
        StreamingPlatform platform,
        string accountId,
        string displayName,
        string assignedChannelsText,
        IReadOnlyList<PlatformAccountGrantViewModel> grants,
        bool canAuthorize,
        bool supportsWebChat,
        bool hasWebChatSession,
        PlatformAuthMethodDescriptor apiAuthMethod,
        PlatformAuthMethodDescriptor? webChatMethod,
        string? oauthMethodLabel,
        Func<PlatformAccountCardViewModel, PlatformAuthRole, Task> addRole,
        Func<PlatformAccountCardViewModel, Task> signOut,
        Func<PlatformAccountCardViewModel, Task> signInWebChat,
        Func<PlatformAccountCardViewModel, Task> resetWebChat)
    {
        Platform = platform;
        AccountId = accountId;
        DisplayName = displayName;
        AssignedChannelsText = assignedChannelsText;
        Grants = grants;
        CanAuthorize = canAuthorize;
        SupportsWebChat = supportsWebChat;
        HasWebChatSession = hasWebChatSession;
        ApiAuthMethod = apiAuthMethod;
        WebChatMethod = webChatMethod;
        OAuthMethodLabel = oauthMethodLabel;
        AuthMethods = webChatMethod is null ? [apiAuthMethod] : [apiAuthMethod, webChatMethod];
        _addRole = addRole;
        _signOut = signOut;
        _signInWebChat = signInWebChat;
        _resetWebChat = resetWebChat;

        var botGrant = grants.FirstOrDefault(static g => g.Role == PlatformAuthRole.Bot);
        var broadcasterGrant = grants.FirstOrDefault(static g => g.Role == PlatformAuthRole.Broadcaster);
        HasBotRole = botGrant is not null;
        HasBroadcasterRole = broadcasterGrant is not null;
        BotBadgeSeverity = botGrant?.TokenStatusSeverity ?? StatusSeverity.None;
        BroadcasterBadgeSeverity = broadcasterGrant?.TokenStatusSeverity ?? StatusSeverity.None;
    }

    public StreamingPlatform Platform { get; }

    public string AccountId { get; }

    public string DisplayName { get; }

    public string AssignedChannelsText { get; }

    public IReadOnlyList<PlatformAccountGrantViewModel> Grants { get; }

    public bool CanAuthorize { get; }

    public bool CanRemove { get; init; }

    public bool SupportsWebChat { get; }

    public bool HasWebChatSession { get; }

    public PlatformAuthMethodDescriptor ApiAuthMethod { get; }

    public PlatformAuthMethodDescriptor? WebChatMethod { get; }

    public IReadOnlyList<PlatformAuthMethodDescriptor> AuthMethods { get; }

    public string? OAuthMethodLabel { get; }

    public bool HasOAuthMethodLabel => !string.IsNullOrWhiteSpace(OAuthMethodLabel);

    public string? TestingOAuthNotice { get; init; }

    public bool HasTestingOAuthWarning => !string.IsNullOrWhiteSpace(TestingOAuthNotice);

    public string ApiAuthStatusText => $"API / OAuth: {ApiAuthMethod.StatusText}";

    public StatusSeverity ApiAuthStatusSeverity => MapStatusSeverity(ApiAuthMethod.Status);

    public string WebChatStatusText => HasWebChatSession ? "Вход для чата в окне: подключён" : "Вход для чата в окне: не подключён";

    public StatusSeverity WebChatStatusSeverity => HasWebChatSession ? StatusSeverity.Success : StatusSeverity.Warning;

    public bool CanSignInWebChat => SupportsWebChat && !HasWebChatSession;

    public bool CanResetWebChat => SupportsWebChat && HasWebChatSession;

    public bool HasBotRole { get; }

    public bool HasBroadcasterRole { get; }

    public bool CanAddBotRole => CanAuthorize && !HasBotRole;

    public bool CanAddBroadcasterRole => CanAuthorize && !HasBroadcasterRole;

    public StatusSeverity BotBadgeSeverity { get; }

    public StatusSeverity BroadcasterBadgeSeverity { get; }

    private static StatusSeverity MapStatusSeverity(PlatformAuthMethodStatus status) => status switch
    {
        PlatformAuthMethodStatus.Ready => StatusSeverity.Success,
        PlatformAuthMethodStatus.Attention => StatusSeverity.Warning,
        PlatformAuthMethodStatus.Missing => StatusSeverity.Info,
        _ => StatusSeverity.None,
    };

    [RelayCommand(CanExecute = nameof(CanAddBotRole))]
    private Task AddBotRoleAsync() => _addRole(this, PlatformAuthRole.Bot);

    [RelayCommand(CanExecute = nameof(CanAddBroadcasterRole))]
    private Task AddBroadcasterRoleAsync() => _addRole(this, PlatformAuthRole.Broadcaster);

    [RelayCommand]
    private Task SignOutAsync() => _signOut(this);

    [RelayCommand(CanExecute = nameof(CanSignInWebChat))]
    private Task SignInWebChatAsync() => _signInWebChat(this);

    [RelayCommand(CanExecute = nameof(CanResetWebChat))]
    private Task ReconnectWebChatAsync() => _signInWebChat(this);

    [RelayCommand(CanExecute = nameof(CanResetWebChat))]
    private Task ResetWebChatAsync() => _resetWebChat(this);
}

public sealed record AccountPermissionStatus(string Name, string Status, StatusSeverity Severity);

public sealed partial class PlatformAccountGrantViewModel : ObservableObject
{
    private readonly IPlatformAccountLogin? _login;
    private readonly Func<PlatformAccountGrantViewModel, Task> _reauthorizeAsync;
    private readonly Func<PlatformAccountGrantViewModel, Task> _refreshAsync;
    private readonly Func<PlatformAccountGrantViewModel, Task> _validateAsync;
    private readonly Func<PlatformAccountGrantViewModel, Task> _saveManualEditsAsync;
    private readonly Func<PlatformAccountGrantViewModel, Task> _removeRoleAsync;
    private readonly string _initialAccessToken;
    private readonly string _initialRefreshToken;
    private readonly string _initialScopesText;
    private string? _accessTokenDraftBase;
    private string? _refreshTokenDraftBase;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualEdits))]
    [NotifyCanExecuteChangedFor(nameof(SaveManualEditsCommand), nameof(ValidateTokenCommand))]
    private string _accessTokenValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualEdits))]
    [NotifyCanExecuteChangedFor(nameof(SaveManualEditsCommand), nameof(RefreshTokenCommand))]
    private string _refreshTokenValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManualEdits))]
    [NotifyCanExecuteChangedFor(nameof(SaveManualEditsCommand))]
    private string _scopesText;

    [ObservableProperty]
    private string? _actionStatusText;

    [ObservableProperty]
    private StatusSeverity _actionStatusSeverity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PermissionsLabel))]
    private bool _isPermissionsExpanded;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReauthorizeCommand), nameof(RefreshTokenCommand), nameof(ValidateTokenCommand),
        nameof(SaveManualEditsCommand), nameof(RemoveRoleCommand), nameof(ResetScopesCommand))]
    private bool _isWorking;

    public PlatformAccountGrantViewModel(
        StreamingPlatform platform,
        string accountId,
        string accountDisplayName,
        PlatformAuthRole role,
        string contextId,
        bool isDefault,
        string accessToken,
        string refreshToken,
        string[] expectedScopes,
        string[] storedScopes,
        bool hasScopeMismatch,
        string tokenStatusText,
        StatusSeverity tokenStatusSeverity,
        string tokenExpiryText,
        bool canAuthorize,
        IPlatformAccountLogin? login,
        Func<PlatformAccountGrantViewModel, Task> reauthorizeAsync,
        Func<PlatformAccountGrantViewModel, Task> refreshAsync,
        Func<PlatformAccountGrantViewModel, Task> validateAsync,
        Func<PlatformAccountGrantViewModel, Task> saveManualEditsAsync,
        Func<PlatformAccountGrantViewModel, Task> removeRoleAsync)
    {
        Platform = platform;
        AccountId = accountId;
        AccountDisplayName = accountDisplayName;
        Role = role;
        ContextId = contextId;
        IsDefault = isDefault;
        CanAuthorize = canAuthorize;
        _login = login;
        TokenStatusText = tokenStatusText;
        TokenStatusSeverity = tokenStatusSeverity;
        TokenExpiryText = tokenExpiryText;
        HasScopeMismatch = hasScopeMismatch;
        ExpectedScopesSummary = expectedScopes.Length > 0 ? string.Join(" ", expectedScopes) : "–";
        GrantedScopesSummary = storedScopes.Length > 0 ? string.Join(" ", storedScopes) : "–";

        _initialAccessToken = accessToken ?? string.Empty;
        _initialRefreshToken = refreshToken ?? string.Empty;
        _initialScopesText = string.Join(" ", expectedScopes);
        _accessTokenValue = _initialAccessToken;
        _refreshTokenValue = _initialRefreshToken;
        _scopesText = _initialScopesText;

        _reauthorizeAsync = reauthorizeAsync;
        _refreshAsync = refreshAsync;
        _validateAsync = validateAsync;
        _saveManualEditsAsync = saveManualEditsAsync;
        _removeRoleAsync = removeRoleAsync;
    }

    public StreamingPlatform Platform { get; }

    public string AccountId { get; }

    public string AccountDisplayName { get; }

    public PlatformAuthRole Role { get; }

    public string RoleTitle => Role == PlatformAuthRole.Bot ? "Бот" : "Стример";

    public string ContextId { get; }

    public bool IsDefault { get; }

    public string ContextDisplay => IsDefault ? "Основной (default)" : ContextId;

    public bool CanAuthorize { get; }

    public bool CanRemove { get; init; }

    public bool SupportsEditableScopes => _login?.SupportsEditableScopes == true;

    public bool SupportsTokenValidation => _login?.SupportsTokenValidation == true;

    public string TokenStatusText { get; }

    public StatusSeverity TokenStatusSeverity { get; }

    public string TokenExpiryText { get; }

    public IReadOnlyList<AccountPermissionStatus> Permissions { get; init; } = [];

    public bool HasPermissions => Permissions.Count > 0;

    public string PermissionsLabel
    {
        get
        {
            if (IsPermissionsExpanded)
            {
                return "Скрыть возможности";
            }

            var available = Permissions.Count(static permission => permission.Severity == StatusSeverity.Success);
            return $"Возможности · подтверждено {available} из {Permissions.Count}";
        }
    }

    [RelayCommand]
    private void TogglePermissions() => IsPermissionsExpanded = !IsPermissionsExpanded;

    public string ExpectedScopesSummary { get; }

    public string GrantedScopesSummary { get; }

    public bool HasScopeMismatch { get; }

    internal string InitialAccessToken => _initialAccessToken;

    internal string InitialRefreshToken => _initialRefreshToken;

    internal bool SaveWhenIdle { get; set; }

    internal string AccessTokenEditBase => _accessTokenDraftBase ?? _initialAccessToken;

    internal string RefreshTokenEditBase => _refreshTokenDraftBase ?? _initialRefreshToken;

    internal bool IsAccessTokenEdited => !string.Equals(AccessTokenValue, _initialAccessToken, StringComparison.Ordinal);

    internal bool IsRefreshTokenEdited => !string.Equals(RefreshTokenValue, _initialRefreshToken, StringComparison.Ordinal);

    internal bool IsScopesEdited => SupportsEditableScopes && !string.Equals(ScopesText, _initialScopesText, StringComparison.Ordinal);

    public bool HasManualEdits => IsAccessTokenEdited || IsRefreshTokenEdited || IsScopesEdited;

    partial void OnAccessTokenValueChanged(string value)
    {
        if (!IsAccessTokenEdited)
        {
            _accessTokenDraftBase = null;
        }
    }

    partial void OnRefreshTokenValueChanged(string value)
    {
        if (!IsRefreshTokenEdited)
        {
            _refreshTokenDraftBase = null;
        }
    }

    internal void ApplyDraft(string? accessToken, string? refreshToken, string? scopesText,
        string initialAccessToken, string initialRefreshToken)
    {
        if (accessToken is not null)
        {
            AccessTokenValue = accessToken;
            _accessTokenDraftBase = IsAccessTokenEdited ? initialAccessToken : null;
        }

        if (refreshToken is not null)
        {
            RefreshTokenValue = refreshToken;
            _refreshTokenDraftBase = IsRefreshTokenEdited ? initialRefreshToken : null;
        }

        if (scopesText is not null && SupportsEditableScopes)
        {
            ScopesText = scopesText;
        }
    }

    public string[] GetRequestedScopes()
    {
        var parsed = ScopesText.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return _login is not null
            ? _login.MergeRequestedScopes(Role, parsed)
            : parsed;
    }

    public void SetActionStatus(string message, StatusSeverity severity)
    {
        ActionStatusSeverity = severity;
        ActionStatusText = message;
    }

    private bool CanReauthorize() => CanAuthorize && !IsWorking;

    private bool CanRefresh() => !IsWorking && !string.IsNullOrWhiteSpace(RefreshTokenValue);

    private bool CanValidate() => SupportsTokenValidation && !IsWorking && !string.IsNullOrWhiteSpace(AccessTokenValue);

    private bool CanSaveManualEdits() => !IsWorking && HasManualEdits;

    private bool CanResetScopes() => SupportsEditableScopes && !IsWorking;

    private bool CanRemoveRole() => !IsWorking;

    [RelayCommand(CanExecute = nameof(CanReauthorize))]
    private async Task ReauthorizeAsync()
    {
        IsWorking = true;
        try
        {
            await _reauthorizeAsync(this);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshTokenAsync()
    {
        IsWorking = true;
        try
        {
            await _refreshAsync(this);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanValidate))]
    private async Task ValidateTokenAsync()
    {
        IsWorking = true;
        try
        {
            await _validateAsync(this);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanResetScopes))]
    private void ResetScopes()
    {
        if (_login is null)
        {
            return;
        }

        ScopesText = string.Join(" ", _login.GetDefaultScopes(Role));
        SetActionStatus("Права сброшены к стандартным. Нажмите «Сохранить правки» или «Переавторизовать».", StatusSeverity.Info);
    }

    [RelayCommand(CanExecute = nameof(CanSaveManualEdits))]
    private async Task SaveManualEditsAsync()
    {
        IsWorking = true;
        try
        {
            await _saveManualEditsAsync(this);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveRole))]
    private async Task RemoveRoleAsync()
    {
        IsWorking = true;
        try
        {
            await _removeRoleAsync(this);
        }
        finally
        {
            IsWorking = false;
        }
    }
}

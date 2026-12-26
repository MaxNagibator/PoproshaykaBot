using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public sealed record ChannelSwitchModeOption(ChannelSwitchMode Mode, string DisplayName);

public sealed record PreselectedNextChannelOption(string? ChannelId, string DisplayName);

public sealed partial class ChannelCatalogSettingsSectionViewModel : ObservableObject, IDisposable
{
    private static readonly ChannelSwitchModeOption[] AllSwitchModeOptions =
    [
        new(ChannelSwitchMode.Manual, "Ручное переключение"),
        new(ChannelSwitchMode.PreselectedNext, "Заранее выбранный следующий канал"),
        new(ChannelSwitchMode.AutoDiscover, "Автопоиск старта на наблюдаемых каналах"),
    ];

    private readonly ChannelCatalogStore _catalogStore;
    private readonly ILogger<ChannelCatalogSettingsSectionViewModel>? _logger;
    private readonly IChatPlatformRegistry? _platformRegistry;
    private readonly IChannelSwitchCoordinator? _switchCoordinator;
    private readonly ChannelCatalogObsOutputs _obsOutputs;
    private readonly IDialogService? _dialogService;
    private readonly ChannelIdClipboardFeedback _clipboardFeedback;
    private readonly Dictionary<StreamingPlatform, IPlatformChannelAdapter> _adapters;
    private readonly ChannelCatalogAccounts _accounts;
    private readonly ChannelCatalogDraft _draft = new();
    private readonly ChannelCatalogRoleVerification _roleVerification;
    private readonly ChannelCatalogAutosave _autosave;
    private bool _suppressUpdates;
    private bool _disposed;
    private int _draftGeneration;
    private int _viewGeneration;
    private string? _lastValidationWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResolveChannel), nameof(SupportsOwnChannelAuthorization), nameof(SupportsDefaultBotAuthorization),
        nameof(PlatformDisplayName), nameof(PlatformChannelsTitle), nameof(SelectedSwitchModeDescription))]
    [NotifyCanExecuteChangedFor(nameof(AddChannelCommand), nameof(AuthorizeOwnChannelCommand), nameof(AuthorizeDefaultBotCommand))]
    private StreamingPlatform _selectedPlatform = StreamingPlatform.Twitch;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AuthorizeOwnChannelCommand), nameof(AuthorizeDefaultBotCommand))]
    private bool _isAuthorizingAccount;

    [ObservableProperty]
    private string _newChannelInput = string.Empty;

    [ObservableProperty]
    private string? _statusNotice;

    [ObservableProperty]
    private StatusSeverity _statusNoticeSeverity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStepDependencyNotice))]
    private string? _stepDependencyNotice;

    [ObservableProperty]
    private ChannelCatalogItemViewModel? _selectedChannel;

    public bool HasStepDependencyNotice => !string.IsNullOrWhiteSpace(StepDependencyNotice);

    public System.Windows.Input.ICommand? OpenPrerequisiteStepCommand { get; private set; }

    public string PrerequisiteStepActionLabel { get; private set; } = string.Empty;

    public bool CanOpenPrerequisiteStep =>
        OpenPrerequisiteStepCommand is not null && !string.IsNullOrWhiteSpace(PrerequisiteStepActionLabel);

    internal void SetPrerequisiteStep(string? actionLabel, System.Windows.Input.ICommand? command)
    {
        PrerequisiteStepActionLabel = actionLabel ?? string.Empty;
        OpenPrerequisiteStepCommand = command;
        OnPropertyChanged(nameof(PrerequisiteStepActionLabel));
        OnPropertyChanged(nameof(OpenPrerequisiteStepCommand));
        OnPropertyChanged(nameof(CanOpenPrerequisiteStep));
    }

    public ChannelCatalogSettingsSectionViewModel(
        ChannelCatalogStore catalogStore,
        IEnumerable<IPlatformChannelAdapter>? adapters = null,
        AccountsStore? twitchAccountsStore = null,
        YouTubeAccountsStore? youtubeAccountsStore = null,
        ITwitchOAuthService? twitchOAuth = null,
        IYouTubeOAuthService? youtubeOAuth = null,
        SettingsManager? settingsManager = null,
        YouTubeSettingsStore? youtubeSettingsStore = null,
        IShellLauncher? shellLauncher = null,
        TimeProvider? timeProvider = null,
        IEmbeddedTwitchAuthDialog? embeddedTwitchAuth = null,
        ILogger<ChannelCatalogSettingsSectionViewModel>? logger = null,
        IChatPlatformRegistry? platformRegistry = null,
        IEventBus? eventBus = null,
        IEnumerable<IPlatformAccountDirectory>? accountDirectories = null,
        IEnumerable<IPlatformAccountLogin>? accountLogins = null,
        IChannelSwitchCoordinator? switchCoordinator = null,
        ObsIntegrationService? obsIntegration = null,
        ObsIntegrationStore? obsIntegrationStore = null,
        IUiDispatcher? uiDispatcher = null,
        TimeSpan? textEditDebounceDelay = null,
        TimeSpan? autoVerifyDelay = null,
        IDialogService? dialogService = null,
        IClipboardService? clipboard = null)
    {
        ArgumentNullException.ThrowIfNull(catalogStore);
        _catalogStore = catalogStore;
        _logger = logger;
        _platformRegistry = platformRegistry;
        _switchCoordinator = switchCoordinator;
        _obsOutputs = new(_draft, obsIntegration, obsIntegrationStore, logger);
        _dialogService = dialogService;
        var clock = timeProvider ?? TimeProvider.System;
        _clipboardFeedback = new(clipboard, uiDispatcher, clock, logger, () => _disposed);
        _autosave = new(catalogStore, _draft, clock, logger, uiDispatcher, textEditDebounceDelay,
            () => _disposed, CommitCatalogChange, () => OnPropertyChanged(nameof(HasPendingEdits)));

        _adapters = (adapters ?? []).ToDictionary(static a => a.Platform);
        _roleVerification = new(
            _draft, _adapters, clock, uiDispatcher,
            autoVerifyDelay ?? (uiDispatcher is not null ? TimeSpan.Zero : TimeSpan.FromMilliseconds(50)),
            logger, () => _disposed, () => OnPropertyChanged(nameof(HasPendingRoleVerification)),
            platform => CatalogStateChanged?.Invoke(platform));
        var directories = PlatformAccountLoginDefaults.BuildDirectories(
            accountDirectories, twitchAccountsStore, youtubeAccountsStore);
        var logins = PlatformAccountLoginDefaults.Build(
            accountLogins,
            settingsManager,
            twitchAccountsStore,
            twitchOAuth,
            youtubeSettingsStore,
            youtubeAccountsStore,
            youtubeOAuth,
            shellLauncher,
            clock,
            embeddedTwitchAuth,
            eventBus: eventBus);
        _accounts = new(
            _adapters, directories, logins, settingsManager, youtubeSettingsStore, youtubeAccountsStore, logger, eventBus,
            () => IsAuthorizingAccount, value => IsAuthorizingAccount = value,
            platform =>
            {
                RefreshAccountOptions(platform);
                AccountsChanged?.Invoke(this, platform);
            });
    }

    public event EventHandler? Edited;

    public event EventHandler<StreamingPlatform>? AccountsChanged;

    public event Action<StreamingPlatform>? CatalogStateChanged;

    public bool HasPendingEdits => _autosave.HasPendingEdits;

    public bool HasPendingRoleVerification =>
        _draft.Channels.Any(static channel => channel.Roles.Any(static role => role.IsPendingVerification));

    public void DiscardPendingEdits()
    {
        if (_disposed || !(HasPendingEdits || HasPendingRoleVerification))
        {
            return;
        }

        var selectedChannelId = SelectedChannel?.ChannelId;
        Load();
        if (!string.IsNullOrEmpty(selectedChannelId))
        {
            SelectedChannel = VisibleChannels.FirstOrDefault(channel =>
                string.Equals(channel.ChannelId, selectedChannelId, StringComparison.Ordinal))
                ?? SelectedChannel;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _obsOutputs.InvalidateRefresh();
        _autosave.StopTextDebounce();
        _roleVerification.CancelPending();
        _clipboardFeedback.CancelAll();
    }

    internal void SetCredentialDrafts(OAuthSettingsViewModel? twitch, YouTubeSettingsSectionViewModel? youtube) =>
        _accounts.SetCredentialDrafts(twitch, youtube);

    public string PlatformDisplayName =>
        _platformRegistry?.Find(SelectedPlatform)?.DisplayName ?? PlatformVisuals.GetDisplayName(SelectedPlatform);

    public string PlatformChannelsTitle => $"Каналы {PlatformDisplayName}";

    public int VisibleChannelCount => VisibleChannels.Count;

    public bool HasMultipleChannels => VisibleChannelCount > 1;

    public string SelectedSwitchModeDescription => SelectedSwitchModeOption.Mode switch
    {
        ChannelSwitchMode.PreselectedNext => "При запуске эфира на заранее выбранном канале бот переключится на него автоматически.",
        ChannelSwitchMode.AutoDiscover => "Бот отслеживает все наблюдаемые каналы и переключается на тот, где начался эфир.",
        _ => "Активный канал переключается вручную кнопкой «Сделать активным».",
    };

    public IReadOnlyList<ChannelSwitchModeOption> SwitchModeOptions =>
        SupportsAutomaticSwitching ? AllSwitchModeOptions : [AllSwitchModeOptions[0]];

    public bool CanResolveChannel => _adapters.ContainsKey(SelectedPlatform);

    public bool SupportsOwnChannelAuthorization => CanAuthorizeAccount(SelectedPlatform);

    public bool SupportsDefaultBotAuthorization => CanAuthorizeAccount(SelectedPlatform);

    private bool SupportsAutomaticSwitching =>
        HasCapability(SelectedPlatform, PlatformCapabilities.MultiChannelMonitoring);

    private bool HasCapability(StreamingPlatform platform, PlatformCapabilities capability) =>
        _adapters.TryGetValue(platform, out var adapter) && adapter.Capabilities.HasFlag(capability);

    private bool CanAuthorizeAccount(StreamingPlatform platform) =>
        _accounts.CanAuthorize(platform);

    public ObservableCollection<ChannelCatalogItemViewModel> VisibleChannels { get; } = [];

    public ObservableCollection<string> AvailableObsOutputs => _obsOutputs.AvailableObsOutputs;

    public IReadOnlyList<PreselectedNextChannelOption> PreselectedNextOptions { get; private set; } = [];

    public bool IsPreselectedNextMode =>
        SupportsAutomaticSwitching
        && _draft.GetSwitchMode(SelectedPlatform) == ChannelSwitchMode.PreselectedNext;

    public PreselectedNextChannelOption SelectedPreselectedNextOption
    {
        get
        {
            var id = _draft.GetPreselectedNextId(SelectedPlatform);
            return PreselectedNextOptions.FirstOrDefault(o => string.Equals(o.ChannelId, id, StringComparison.Ordinal))
                ?? (PreselectedNextOptions.Count > 0 ? PreselectedNextOptions[0] : new(null, "Не выбран"));
        }
        set
        {
            if (value is null || !PreselectedNextOptions.Contains(value))
            {
                return;
            }

            var nextId = value.ChannelId;
            if (string.Equals(_draft.GetPreselectedNextId(SelectedPlatform), nextId, StringComparison.Ordinal))
            {
                return;
            }

            _draft.SetPreselectedNext(SelectedPlatform, nextId);
            RefreshPreselectedNextFlags(SelectedPlatform);
            OnPropertyChanged();
            NotifyEdited();
        }
    }

    public bool HasChannels => VisibleChannels.Count > 0;

    public string ActiveChannelName => VisibleChannels.FirstOrDefault(static channel => channel.IsActive)?.DisplayName
        ?? "не выбран";

    internal void SelectActiveChannel()
    {
        var activeId = _catalogStore.GetActiveChannel(SelectedPlatform)?.ChannelId;
        var activeChannel = VisibleChannels.FirstOrDefault(channel => channel.ChannelId == activeId);
        if (activeChannel is not null && _draft.TrySyncActiveChannel(SelectedPlatform, activeId))
        {
            foreach (var channel in VisibleChannels)
            {
                channel.IsActive = ReferenceEquals(channel, activeChannel);
            }
        }

        SelectedChannel = activeChannel
            ?? VisibleChannels.FirstOrDefault(channel => channel.IsActive)
            ?? VisibleChannels.FirstOrDefault();
        OnPropertyChanged(nameof(ActiveChannelName));
    }

    public ChannelSwitchModeOption SelectedSwitchModeOption
    {
        get
        {
            var mode = _draft.GetSwitchMode(SelectedPlatform);
            return SwitchModeOptions.FirstOrDefault(o => o.Mode == mode) ?? AllSwitchModeOptions[0];
        }
        set
        {
            if (value is null || !SwitchModeOptions.Contains(value))
            {
                return;
            }

            if (_draft.GetSwitchMode(SelectedPlatform) == value.Mode)
            {
                return;
            }

            _draft.SetSwitchMode(SelectedPlatform, value.Mode);
            RefreshPreselectedNextFlags(SelectedPlatform);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPreselectedNextMode));
            OnPropertyChanged(nameof(SelectedSwitchModeDescription));
            NotifyEdited();
        }
    }

    public void Load()
    {
        _draftGeneration++;
        _viewGeneration++;
        _autosave.StopTextDebounce();
        _roleVerification.CancelPending();
        _clipboardFeedback.CancelAll();
        _suppressUpdates = true;
        try
        {
            _draft.Clear();
            _roleVerification.ClearAssignments();
            StatusNotice = null;
            _lastValidationWarning = null;

            _draft.Load(_catalogStore.Load(), (entry, isActive) => CreateChannelItem(entry, isActive, isNew: false),
                _roleVerification.TrackAssignments);

            _obsOutputs.Load();

            RefreshPlatformView();
        }
        finally
        {
            _suppressUpdates = false;
        }

        _autosave.ClearPendingCommit();
        OnPropertyChanged(nameof(HasPendingRoleVerification));
    }

    [RelayCommand]
    private Task RefreshObsOutputsAsync() => _obsOutputs.RefreshObsOutputsAsync();

    public void ApplyTo(ChannelsSettings target) => ApplyTo(target, applyActive: true);

    internal void ApplyTo(ChannelsSettings target, bool applyActive) => _draft.ApplyTo(target, applyActive);

    internal IReadOnlyList<ChannelCatalogEntry> GetPendingActiveChanges(ChannelsSettings target) =>
        _draft.GetPendingActiveChanges(target);

    internal void AcceptSavedCatalog(ChannelsSettings saved)
    {
        _draft.AcceptSavedCatalog(saved);

        RefreshPreselectedNextOptions();
        RefreshPreselectedNextFlags(SelectedPlatform);
        OnPropertyChanged(nameof(SelectedSwitchModeOption));
        OnPropertyChanged(nameof(IsPreselectedNextMode));
        OnPropertyChanged(nameof(SelectedSwitchModeDescription));
    }

    public string? ValidateAssignments()
    {
        foreach (var channel in _draft.Channels.Where(channel => channel.Platform == SelectedPlatform))
        {
            var pending = channel.Roles.FirstOrDefault(static role => role.IsPendingVerification);
            if (pending is not null)
            {
                var platformName = _platformRegistry?.Find(channel.Platform)?.DisplayName ?? PlatformVisuals.GetDisplayName(channel.Platform);
                if (pending.NeedsRoleGrant)
                {
                    return $"Выдайте права роли «{pending.Title}» для аккаунта «{pending.AccountDisplayName ?? pending.AccountId}» на канале «{channel.DisplayName}» ({platformName}) или выберите другой аккаунт.";
                }

                return $"Проверьте доступ аккаунта «{pending.Title}» на канале «{channel.DisplayName}» ({platformName}).";
            }
        }

        return null;
    }

    partial void OnSelectedPlatformChanged(StreamingPlatform value)
    {
        _viewGeneration++;
        _obsOutputs.InvalidateRefresh();
        FlushPendingEdits();
        StatusNotice = null;
        _lastValidationWarning = null;
        RefreshPlatformView();
        RefreshValidationNotice();
    }

    private bool CanAuthorizeOwnChannel() => !IsAuthorizingAccount && CanAuthorizeAccount(SelectedPlatform);

    private bool CanAuthorizeDefaultBot() => !IsAuthorizingAccount && !HasChannels && SupportsDefaultBotAuthorization;

    [RelayCommand(CanExecute = nameof(CanAuthorizeDefaultBot))]
    private async Task AuthorizeDefaultBotAsync()
    {
        var platform = SelectedPlatform;
        var view = _viewGeneration;
        await _accounts.AuthorizeAccountAsync(platform, PlatformAuthRole.Bot,
            (message, severity) => ReportAuthorizationNotice(view, message, severity), useDefaultContext: true);
    }

    [RelayCommand(CanExecute = nameof(CanAuthorizeOwnChannel))]
    private async Task AuthorizeOwnChannelAsync()
    {
        var platform = SelectedPlatform;
        var view = _viewGeneration;
        StatusNotice = null;
        var account = await _accounts.AuthorizeAccountAsync(platform, PlatformAuthRole.Broadcaster,
            (message, severity) => ReportAuthorizationNotice(view, message, severity));
        if (account is null || !IsCurrentView(view))
        {
            return;
        }

        var item = AddOrSelectChannel(account.OwnChannel);
        var role = item.Roles.Single(candidate => candidate.Role == PlatformAuthRole.Broadcaster);
        role.Assign(account.OwnChannel.Channel.ChannelId, account.ContextId);
        _roleVerification.TrackAssignments(item);
        await _roleVerification.VerifyAccessAsync(item, role, CancellationToken.None);
    }

    private bool IsCurrentView(int view) => !_disposed && view == _viewGeneration;

    private void ReportAuthorizationNotice(int view, string message, StatusSeverity severity)
    {
        if (IsCurrentView(view))
        {
            SetNotice(message, severity);
        }
    }

    private async Task AuthorizeRoleAsync(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role)
    {
        var selectedAccountId = role.AccountId;
        var selectedContextId = role.ContextId;
        var account = await _accounts.AuthorizeAccountAsync(item.Platform, role.Role, role.SetStatus);
        if (account is null || !_draft.Channels.Contains(item)
            || selectedAccountId != role.AccountId
            || (!string.IsNullOrEmpty(selectedContextId) && selectedContextId != role.ContextId))
        {
            return;
        }

        role.Assign(account.OwnChannel.Channel.ChannelId, account.ContextId);
        _roleVerification.TrackAssignments(item);
        await _roleVerification.VerifyAccessAsync(item, role, CancellationToken.None);
    }

    private void SetNotice(string message, StatusSeverity severity)
    {
        StatusNoticeSeverity = severity;
        StatusNotice = message;
    }

    [RelayCommand(CanExecute = nameof(CanResolveChannel))]
    private async Task AddChannelAsync()
    {
        var input = NewChannelInput.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        var targetPlatform = SelectedPlatform;
        var draft = _draftGeneration;
        StatusNotice = null;
        if (!_adapters.TryGetValue(targetPlatform, out var adapter))
        {
            SetNotice("Адаптер площадки не зарегистрирован.", StatusSeverity.Error);
            return;
        }

        ResolvedChannelIdentity? resolved;
        try
        {
            var contextId = (_accounts.ListAccounts(targetPlatform) ?? [])
                .SelectMany(account => account.Authorizations)
                .Where(grant => grant.HasToken)
                .OrderBy(grant => targetPlatform == StreamingPlatform.YouTube && grant.Role == PlatformAuthRole.Bot ? 0 : 1)
                .FirstOrDefault()?.ContextId;
            resolved = await adapter.ResolveChannelIdentityAsync(input, contextId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.ChannelResolveFailed(ex, targetPlatform, ex.GetType().Name);
            if (draft == _draftGeneration && SelectedPlatform == targetPlatform)
            {
                SetNotice($"Не удалось определить канал. {StreamingErrorMessages.SafeMessage(ex)}", StatusSeverity.Error);
            }
            return;
        }

        if (draft != _draftGeneration)
        {
            return;
        }

        if (resolved is null || !resolved.Channel.IsValid || resolved.Channel.Platform != targetPlatform)
        {
            if (SelectedPlatform == targetPlatform)
            {
                SetNotice("Не удалось определить идентификатор канала. Проверьте ввод и авторизацию площадки.", StatusSeverity.Error);
            }
            return;
        }

        AddOrSelectChannel(resolved);
        if (targetPlatform == SelectedPlatform && NewChannelInput.Trim() == input)
        {
            NewChannelInput = string.Empty;
        }
    }

    private ChannelCatalogItemViewModel AddOrSelectChannel(ResolvedChannelIdentity channel)
    {
        var (platform, channelId) = (channel.Channel.Platform, channel.Channel.ChannelId);
        var existing = _draft.Channels.FirstOrDefault(candidate => candidate.Platform == platform && candidate.ChannelId == channelId);
        if (existing is not null)
        {
            if (SelectedPlatform == platform)
            {
                SelectedChannel = existing;
                SetNotice($"Канал «{existing.DisplayName}» уже добавлен.", StatusSeverity.Info);
            }
            return existing;
        }

        var entry = new ChannelCatalogEntry
        {
            Platform = platform,
            ChannelId = channelId,
            DisplayName = channel.DisplayName,
            Handle = channel.Handle,
            ChannelUrl = channel.ChannelUrl,
            KnownAliases = [channel.DisplayName],
            IsConfigured = true,
            MonitoringEnabled = HasCapability(platform, PlatformCapabilities.BackgroundStreamMonitoring),
            BroadcasterContextId = AuthContextIds.Default,
            BotContextId = AuthContextIds.Default,
        };
        _accounts.PreFillSignedInAccounts(entry, platform, channelId);

        var isFirstForPlatform = _draft.BeginAddChannel(entry.Key);
        var vm = CreateChannelItem(entry, isFirstForPlatform, isNew: true);
        _draft.Add(entry, vm);
        _roleVerification.TrackAssignments(vm);
        if (SelectedPlatform == platform)
        {
            RefreshPlatformView();
            SelectedChannel = vm;
        }
        else
        {
            RefreshAccountOptions(platform);
        }
        CommitCatalogChange(applyActive: isFirstForPlatform, changedPlatform: platform);
        return vm;
    }

    private async Task SetActiveAsync(ChannelCatalogItemViewModel item)
    {
        FlushPendingEdits();
        if (_switchCoordinator is not null)
        {
            var result = await _switchCoordinator.SwitchCatalogChannelAsync(item.ToEntry(includePendingRoles: false), CancellationToken.None);
            if (!result.Succeeded)
            {
                SetNotice(result.ErrorMessage ?? "Не удалось переключить активный канал.", StatusSeverity.Warning);
                return;
            }
        }

        _draft.SetActive(item, alreadySaved: _switchCoordinator is not null);
        OnPropertyChanged(nameof(ActiveChannelName));

        RefreshPreselectedNextFlags(item.Platform);
        CommitCatalogChange(applyActive: _switchCoordinator is null, changedPlatform: item.Platform);
    }

    private async Task RemoveChannelAsync(ChannelCatalogItemViewModel item)
    {
        if (_dialogService is not null)
        {
            var isActive = string.Equals(_draft.GetActiveChannelId(item.Platform), item.ChannelId, StringComparison.Ordinal);
            var prompt = isActive
                ? $"Удалить активный канал «{item.DisplayName}»?\n\nОн исчезнет из каталога, а его роли и привязка OBS будут сброшены."
                : $"Удалить канал «{item.DisplayName}» из каталога?\n\nЕго роли и привязка OBS будут сброшены.";
            if (!_dialogService.ConfirmWarning("Удаление канала", prompt))
            {
                return;
            }
        }

        FlushPendingEdits();
        var wasActive = string.Equals(_draft.GetActiveChannelId(item.Platform), item.ChannelId, StringComparison.Ordinal);
        var next = wasActive
            ? _draft.Channels.FirstOrDefault(c => c.Platform == item.Platform && !ReferenceEquals(c, item))
            : null;
        var key = new ChannelKey(item.Platform, item.ChannelId);
        if (wasActive && _switchCoordinator is { } coordinator)
        {
            var replacement = next?.ToEntry(includePendingRoles: false);
            var result = await coordinator.RemoveActiveCatalogChannelAsync(key, replacement, CancellationToken.None);
            if (_disposed)
            {
                return;
            }

            if (!result.Succeeded)
            {
                SetNotice(result.ErrorMessage ?? "Не удалось удалить активный канал.", StatusSeverity.Warning);
                return;
            }

            var saved = _catalogStore.Load();
            if (saved.Channels.Any(channel => channel.Key == key && channel.IsConfigured))
            {
                return;
            }

            var routing = saved.Platforms.FirstOrDefault(routing => routing.Platform == key.Platform);
            _draft.AcceptRemoval(key, routing);
        }
        else
        {
            _draft.Remove(item, wasActive, next);
        }

        _roleVerification.RemoveChannel(key.Platform, key.ChannelId);
        _clipboardFeedback.Cancel(key);

        RefreshPlatformView();
        if (wasActive && _switchCoordinator is not null)
        {
            RefreshValidationNotice();
            NotifyCatalogChanged(item.Platform);
        }
        else
        {
            CommitCatalogChange(applyActive: true, changedPlatform: item.Platform);
        }
    }

    private void RefreshPlatformView()
    {
        var selectedId = SelectedChannel?.Platform == SelectedPlatform ? SelectedChannel.ChannelId : null;
        VisibleChannels.Clear();
        foreach (var item in _draft.Channels.Where(c => c.Platform == SelectedPlatform))
        {
            VisibleChannels.Add(item);
        }

        RefreshAccountOptions(SelectedPlatform);
        RefreshPreselectedNextOptions();
        RefreshPreselectedNextFlags(SelectedPlatform);
        SelectedChannel = VisibleChannels.FirstOrDefault(channel => channel.ChannelId == selectedId)
            ?? VisibleChannels.FirstOrDefault(channel => channel.IsActive)
            ?? VisibleChannels.FirstOrDefault();
        _obsOutputs.RefreshObsOutputDuplicateWarnings(SelectedPlatform);
        OnPropertyChanged(nameof(HasChannels));
        OnPropertyChanged(nameof(ActiveChannelName));
        OnPropertyChanged(nameof(VisibleChannelCount));
        OnPropertyChanged(nameof(HasMultipleChannels));
        OnPropertyChanged(nameof(SwitchModeOptions));
        OnPropertyChanged(nameof(SelectedSwitchModeOption));
        OnPropertyChanged(nameof(IsPreselectedNextMode));
        OnPropertyChanged(nameof(SelectedSwitchModeDescription));
        AuthorizeDefaultBotCommand.NotifyCanExecuteChanged();
    }

    private void RefreshPreselectedNextFlags(StreamingPlatform platform)
    {
        var isPreselectedMode = HasCapability(platform, PlatformCapabilities.MultiChannelMonitoring)
            && _draft.GetSwitchMode(platform) == ChannelSwitchMode.PreselectedNext;
        var nextId = _draft.GetPreselectedNextId(platform);
        foreach (var item in _draft.Channels.Where(c => c.Platform == platform))
        {
            item.IsPreselectedNext = isPreselectedMode
                && !item.IsActive
                && string.Equals(item.ChannelId, nextId, StringComparison.Ordinal);
        }
    }

    private void RefreshPreselectedNextOptions()
    {
        List<PreselectedNextChannelOption> options = [new(null, "Не выбран")];
        var active = _draft.GetActiveChannelId(SelectedPlatform);
        foreach (var item in _draft.Channels.Where(c => c.Platform == SelectedPlatform && c.ChannelId != active))
        {
            options.Add(new(item.ChannelId, $"{item.DisplayName} ({item.ChannelId})"));
        }

        if (!PreselectedNextOptions.SequenceEqual(options))
        {
            PreselectedNextOptions = options;
            OnPropertyChanged(nameof(PreselectedNextOptions));
        }

        OnPropertyChanged(nameof(SelectedPreselectedNextOption));
    }

    internal void RefreshAccountOptions(StreamingPlatform platform)
    {
        var accounts = _accounts.ListAccounts(platform);
        var canAuthorize = CanAuthorizeAccount(platform);
        var canVerify = _adapters.ContainsKey(platform);
        foreach (var item in _draft.Channels.Where(item => item.Platform == platform))
        {
            foreach (var role in item.Roles)
            {
                role.RefreshAccounts(accounts, canAuthorize, canVerify);
            }

            _roleVerification.TrackAssignments(item);
        }
    }

    public void FlushPendingEdits() => _autosave.FlushPendingEdits();

    private ChannelCatalogItemViewModel CreateChannelItem(ChannelCatalogEntry entry, bool isActive, bool isNew)
    {
        ChannelCatalogItemViewModel? created = null;
        created = new ChannelCatalogItemViewModel(
            entry,
            isActive,
            HasCapability(entry.Platform, PlatformCapabilities.BackgroundStreamMonitoring),
            () => OnChannelEdited(created!),
            _roleVerification.VerifyAccessAsync,
            AuthorizeRoleAsync,
            SetActiveAsync,
            RemoveChannelAsync,
            () => OnChannelTextEdited(created!),
            _clipboardFeedback.Copy)
        {
            IsNew = isNew,
        };
        return created;
    }

    private void NotifyEdited()
    {
        if (_suppressUpdates)
        {
            return;
        }

        CommitCatalogChange(applyActive: false, changedPlatform: SelectedPlatform);
    }

    private void OnChannelEdited(ChannelCatalogItemViewModel item)
    {
        if (_suppressUpdates)
        {
            return;
        }

        _roleVerification.OnAssignmentsEdited(item);

        CommitCatalogChange(applyActive: false, changedPlatform: item.Platform);
    }

    private void OnChannelTextEdited(ChannelCatalogItemViewModel item)
    {
        if (_suppressUpdates)
        {
            return;
        }

        if (item.Platform == SelectedPlatform)
        {
            _obsOutputs.RefreshObsOutputDuplicateWarnings(SelectedPlatform);
            RefreshPreselectedNextOptions();
        }

        _autosave.ScheduleTextCommit(item.Platform);
    }

    private void RefreshValidationNotice()
    {
        if (ValidateAssignments() is { } validationWarning)
        {
            _lastValidationWarning = validationWarning;
            SetNotice(validationWarning, StatusSeverity.Warning);
        }
        else if (StatusNoticeSeverity == StatusSeverity.Warning
            && string.Equals(StatusNotice, _lastValidationWarning, StringComparison.Ordinal))
        {
            StatusNotice = null;
            _lastValidationWarning = null;
        }
    }

    private void CommitCatalogChange(bool applyActive, StreamingPlatform changedPlatform)
    {
        if (_suppressUpdates)
        {
            return;
        }

        const string writeFailed = "Не удалось записать изменения. Они останутся в черновике.";
        if (!_autosave.Save(applyActive, changedPlatform, RefreshBeforeWrite, AcceptSavedCatalog))
        {
            SetNotice(writeFailed, StatusSeverity.Warning);
        }

        NotifyCatalogChanged(changedPlatform);

        void RefreshBeforeWrite()
        {
            if (StatusNotice == writeFailed)
            {
                StatusNotice = null;
            }

            _obsOutputs.RefreshObsOutputDuplicateWarnings(SelectedPlatform);
            RefreshValidationNotice();
            RefreshPreselectedNextOptions();
        }
    }

    private void NotifyCatalogChanged(StreamingPlatform changedPlatform)
    {
        OnPropertyChanged(nameof(HasPendingRoleVerification));
        Edited?.Invoke(this, EventArgs.Empty);
        if (!_roleVerification.IsCheckingPlatform)
        {
            CatalogStateChanged?.Invoke(changedPlatform);
        }
    }

    public string BuildCheckFingerprint(StreamingPlatform platform, bool includeVerification = true) =>
        _roleVerification.BuildCheckFingerprint(platform, _accounts.ListAccounts, includeVerification);

    public Task<MultistreamStepCheckState> CheckPlatformChannelsAsync(
        StreamingPlatform platform,
        bool force,
        Action<int, int, string>? reportProgress = null,
        CancellationToken ct = default) =>
        _roleVerification.CheckPlatformChannelsAsync(platform, force, reportProgress, ct);
}

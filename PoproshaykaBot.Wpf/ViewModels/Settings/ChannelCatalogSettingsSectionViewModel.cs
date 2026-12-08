using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
using PoproshaykaBot.Core.Twitch.Chat;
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
    private readonly YouTubeAccountsStore? _youtubeAccountsStore;
    private readonly SettingsManager? _settingsManager;
    private readonly YouTubeSettingsStore? _youtubeSettingsStore;
    private readonly ILogger<ChannelCatalogSettingsSectionViewModel>? _logger;
    private readonly IChatPlatformRegistry? _platformRegistry;
    private readonly IEventBus? _eventBus;
    private readonly IChannelSwitchCoordinator? _switchCoordinator;
    private readonly ObsIntegrationService? _obsIntegration;
    private readonly ObsIntegrationStore? _obsIntegrationStore;
    private readonly IDialogService? _dialogService;
    private readonly IClipboardService? _clipboard;
    private readonly TimeProvider _timeProvider;
    private readonly IUiDispatcher? _uiDispatcher;
    private readonly TimeSpan _textEditDebounceDelay;
    private readonly TimeSpan _autoVerifyDelay;
    private readonly IUiTimer? _textEditTimer;
    private readonly Dictionary<StreamingPlatform, IPlatformChannelAdapter> _adapters;
    private readonly Dictionary<StreamingPlatform, IPlatformAccountDirectory> _accountDirectories;
    private readonly Dictionary<StreamingPlatform, IPlatformAccountLogin> _accountLogins;
    private readonly Dictionary<StreamingPlatform, Func<string?>> _unsavedCredentialChecks = [];
    private readonly List<ChannelCatalogItemViewModel> _allChannels = [];
    private readonly HashSet<ChannelKey> _removedChannels = [];
    private readonly Dictionary<StreamingPlatform, ChannelSwitchMode> _switchModes = [];
    private readonly Dictionary<StreamingPlatform, ChannelSwitchMode> _initialSwitchModes = [];
    private readonly Dictionary<StreamingPlatform, string?> _initialActiveChannels = [];
    private readonly Dictionary<StreamingPlatform, string?> _draftActiveChannels = [];
    private readonly Dictionary<StreamingPlatform, string?> _initialPreselectedNext = [];
    private readonly Dictionary<StreamingPlatform, string?> _draftPreselectedNext = [];
    private readonly Dictionary<RoleVerifyKey, (string? AccountId, string ContextId, bool HasRoleGrant)> _lastRoleAssignments = [];
    private readonly Dictionary<RoleVerifyKey, CancellationTokenSource> _roleVerifyCts = [];
    private readonly Dictionary<ChannelAccountRoleViewModel, RoleVerificationAttempt> _activeRoleVerifications = [];
    private readonly Dictionary<RoleVerifyKey, IUiTimer> _roleVerifyTimers = [];
    private readonly Dictionary<ChannelKey, CancellationTokenSource> _copyFeedbackCts = [];
    private readonly Dictionary<ChannelKey, IUiTimer> _copyFeedbackTimers = [];
    private CancellationTokenSource? _textEditDelayCts;
    private StreamingPlatform? _pendingCommitPlatform;
    private bool _pendingApplyActive;
    private bool _suppressUpdates;
    private int _activeChannelChecks;
    private bool _disposed;
    private int _draftGeneration;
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
        _youtubeAccountsStore = youtubeAccountsStore;
        _settingsManager = settingsManager;
        _youtubeSettingsStore = youtubeSettingsStore;
        _logger = logger;
        _platformRegistry = platformRegistry;
        _eventBus = eventBus;
        _switchCoordinator = switchCoordinator;
        _obsIntegration = obsIntegration;
        _obsIntegrationStore = obsIntegrationStore;
        _dialogService = dialogService;
        _clipboard = clipboard;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _uiDispatcher = uiDispatcher;
        _textEditDebounceDelay = textEditDebounceDelay ?? TimeSpan.FromMilliseconds(500);
        _autoVerifyDelay = autoVerifyDelay ?? (_uiDispatcher is not null ? TimeSpan.Zero : TimeSpan.FromMilliseconds(50));
        if (_uiDispatcher is not null && _textEditDebounceDelay > TimeSpan.Zero)
        {
            _textEditTimer = _uiDispatcher.CreateTimer(_textEditDebounceDelay, FlushPendingEdits);
        }

        _adapters = (adapters ?? []).ToDictionary(static a => a.Platform);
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
            eventBus: eventBus);
    }

    public event EventHandler? Edited;

    public event EventHandler<StreamingPlatform>? AccountsChanged;

    public event Action<StreamingPlatform>? CatalogStateChanged;

    public bool HasPendingEdits => _pendingCommitPlatform.HasValue;

    public bool HasPendingRoleVerification =>
        _allChannels.Any(static channel => channel.Roles.Any(static role => role.IsPendingVerification));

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
        StopTextDebounce();
        CancelAllRoleVerifications();
        CancelAllCopyFeedback();
    }

    internal void SetCredentialDrafts(OAuthSettingsViewModel? twitch, YouTubeSettingsSectionViewModel? youtube)
    {
        _unsavedCredentialChecks.Clear();
        if (twitch is not null && _settingsManager is not null)
        {
            _unsavedCredentialChecks[StreamingPlatform.Twitch] = () =>
                PlatformStep1Readiness.EvaluateTwitch(twitch, _settingsManager).MissingReason;
        }

        if (youtube is not null && _youtubeSettingsStore is not null && _youtubeAccountsStore is not null)
        {
            _unsavedCredentialChecks[StreamingPlatform.YouTube] = () =>
                PlatformStep1Readiness.EvaluateYouTube(youtube, _youtubeSettingsStore, _youtubeAccountsStore).MissingReason;
        }
    }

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
        _accountLogins.GetValueOrDefault(platform)?.CanAuthorize == true;

    public ObservableCollection<ChannelCatalogItemViewModel> VisibleChannels { get; } = [];

    public ObservableCollection<string> AvailableObsOutputs { get; } = [ObsOutputNames.PrimaryStreamDisplayName];

    public IReadOnlyList<PreselectedNextChannelOption> PreselectedNextOptions { get; private set; } = [];

    public bool IsPreselectedNextMode =>
        SupportsAutomaticSwitching
        && _switchModes.GetValueOrDefault(SelectedPlatform, ChannelSwitchMode.Manual) == ChannelSwitchMode.PreselectedNext;

    public PreselectedNextChannelOption SelectedPreselectedNextOption
    {
        get
        {
            var id = _draftPreselectedNext.GetValueOrDefault(SelectedPlatform);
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
            if (string.Equals(_draftPreselectedNext.GetValueOrDefault(SelectedPlatform), nextId, StringComparison.Ordinal))
            {
                return;
            }

            _draftPreselectedNext[SelectedPlatform] = nextId;
            RefreshPreselectedNextFlags(SelectedPlatform);
            OnPropertyChanged();
            NotifyEdited();
        }
    }

    public bool HasChannels => VisibleChannels.Count > 0;

    internal void SelectActiveChannel()
    {
        var activeId = _catalogStore.GetActiveChannel(SelectedPlatform)?.ChannelId;
        var activeChannel = VisibleChannels.FirstOrDefault(channel => channel.ChannelId == activeId);
        if (activeChannel is not null
            && _draftActiveChannels.GetValueOrDefault(SelectedPlatform) == _initialActiveChannels.GetValueOrDefault(SelectedPlatform))
        {
            _initialActiveChannels[SelectedPlatform] = _draftActiveChannels[SelectedPlatform] = activeId;
            foreach (var channel in VisibleChannels)
            {
                channel.IsActive = ReferenceEquals(channel, activeChannel);
            }
        }

        SelectedChannel = activeChannel
            ?? VisibleChannels.FirstOrDefault(channel => channel.IsActive)
            ?? VisibleChannels.FirstOrDefault();
    }

    public ChannelSwitchModeOption SelectedSwitchModeOption
    {
        get
        {
            var mode = _switchModes.GetValueOrDefault(SelectedPlatform, ChannelSwitchMode.Manual);
            return SwitchModeOptions.FirstOrDefault(o => o.Mode == mode) ?? AllSwitchModeOptions[0];
        }
        set
        {
            if (value is null || !SwitchModeOptions.Contains(value))
            {
                return;
            }

            if (_switchModes.GetValueOrDefault(SelectedPlatform, ChannelSwitchMode.Manual) == value.Mode)
            {
                return;
            }

            _switchModes[SelectedPlatform] = value.Mode;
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
        StopTextDebounce();
        CancelAllRoleVerifications();
        CancelAllCopyFeedback();
        _suppressUpdates = true;
        try
        {
            _allChannels.Clear();
            _removedChannels.Clear();
            _switchModes.Clear();
            _initialSwitchModes.Clear();
            _initialActiveChannels.Clear();
            _draftActiveChannels.Clear();
            _initialPreselectedNext.Clear();
            _draftPreselectedNext.Clear();
            _lastRoleAssignments.Clear();
            StatusNotice = null;
            _lastValidationWarning = null;

            var settings = _catalogStore.Load();
            foreach (var routing in settings.Platforms)
            {
                _initialSwitchModes[routing.Platform] = _switchModes[routing.Platform] = routing.SwitchMode;
                _initialActiveChannels[routing.Platform] = routing.ActiveChannelId;
                _draftActiveChannels[routing.Platform] = routing.ActiveChannelId;
                _initialPreselectedNext[routing.Platform] = routing.PreselectedNextChannelId;
                _draftPreselectedNext[routing.Platform] = routing.PreselectedNextChannelId;
            }

            foreach (var entry in settings.Channels.Where(static c => c.IsConfigured))
            {
                var isActive = string.Equals(_draftActiveChannels.GetValueOrDefault(entry.Platform), entry.ChannelId, StringComparison.Ordinal);
                var item = CreateChannelItem(entry, isActive, isNew: false);
                _allChannels.Add(item);
                SyncRoleAssignmentCache(item);
            }

            RefreshAvailableObsOutputs([]);
            if (_obsIntegration is { IsConnected: true })
            {
                _ = UiAsync.RunGuardedAsync(RefreshObsOutputsAsync, exception => _logger?.LogDebug(exception, "Не удалось обновить список выходов OBS"));
            }

            RefreshPlatformView();
        }
        finally
        {
            _suppressUpdates = false;
        }

        ClearPendingCommit();
        OnPropertyChanged(nameof(HasPendingRoleVerification));
    }

    [RelayCommand]
    private async Task RefreshObsOutputsAsync()
    {
        if (_obsIntegration is null || _obsIntegrationStore is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var outputs = await _obsIntegration
                .ListSecondaryOutputNamesAsync(_obsIntegrationStore.Load(), connectIfNeeded: false, cts.Token)
                .ConfigureAwait(true);
            RefreshAvailableObsOutputs(outputs);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Не удалось загрузить выходы OBS");
        }
    }

    private void RefreshAvailableObsOutputs(IReadOnlyList<string> discoveredOutputs)
    {
        var items = new List<string> { ObsOutputNames.PrimaryStreamDisplayName };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ObsOutputNames.PrimaryStreamDisplayName };

        void AddIfNew(string? candidate)
        {
            var normalized = ObsOutputNames.NormalizeBinding(candidate);
            if (normalized is null || ObsOutputNames.IsPrimaryStreamAlias(normalized))
            {
                return;
            }

            if (seen.Add(normalized))
            {
                items.Add(normalized);
            }
        }

        foreach (var output in discoveredOutputs)
        {
            AddIfNew(output);
        }

        foreach (var channel in _allChannels)
        {
            AddIfNew(channel.ObsOutputName);
        }

        AvailableObsOutputs.Clear();
        foreach (var item in items)
        {
            AvailableObsOutputs.Add(item);
        }
    }

    public void ApplyTo(ChannelsSettings target) => ApplyTo(target, applyActive: true);

    internal void ApplyTo(ChannelsSettings target, bool applyActive)
    {
        ArgumentNullException.ThrowIfNull(target);

        var channels = target.Channels.ToDictionary(static entry => entry.Key);
        foreach (var item in _allChannels)
        {
            var key = new ChannelKey(item.Platform, item.ChannelId);
            if (channels.TryGetValue(key, out var current) && current.IsConfigured)
            {
                item.ApplyEditsTo(current);
            }
            else if (item.IsNew)
            {
                var entry = item.ToEntry();
                foreach (var role in item.Roles.Where(static r => r.IsPendingVerification))
                {
                    ClearRoleFields(entry, role.Role);
                }

                entry.KnownAliases = [.. entry.KnownAliases.Union(current?.KnownAliases ?? [], StringComparer.OrdinalIgnoreCase)];
                channels[key] = entry;
            }
        }

        target.Channels = channels.Values.Where(entry => !entry.IsConfigured || !_removedChannels.Contains(entry.Key)).ToList();

        var existingPlatforms = target.Platforms.ToDictionary(static p => p.Platform);
        var editedModes = _switchModes
            .Where(draft => draft.Value != _initialSwitchModes.GetValueOrDefault(draft.Key, ChannelSwitchMode.Manual))
            .Select(static draft => draft.Key)
            .ToHashSet();
        var editedPlatforms = editedModes
            .Union(_draftActiveChannels.Where(draft => draft.Value != _initialActiveChannels.GetValueOrDefault(draft.Key))
                .Select(static draft => draft.Key))
            .Union(_draftPreselectedNext.Where(draft => draft.Value != _initialPreselectedNext.GetValueOrDefault(draft.Key))
                .Select(static draft => draft.Key))
            .Union(_removedChannels.Select(static channel => channel.Platform));

        foreach (var platform in editedPlatforms)
        {
            existingPlatforms.TryGetValue(platform, out var livePlatform);
            var mode = editedModes.Contains(platform)
                ? _switchModes[platform]
                : livePlatform?.SwitchMode ?? ChannelSwitchMode.Manual;
            var initialActive = _initialActiveChannels.GetValueOrDefault(platform);
            var draftActive = _draftActiveChannels.GetValueOrDefault(platform);
            var activeChangedInDraft = !string.Equals(initialActive, draftActive, StringComparison.Ordinal);

            var finalActive = activeChangedInDraft && applyActive
                ? draftActive
                : livePlatform?.ActiveChannelId;

            if (!string.IsNullOrWhiteSpace(finalActive)
                && !target.Channels.Any(c => c.Platform == platform && c.IsConfigured && c.ChannelId == finalActive))
            {
                var replacement = target.Channels.FirstOrDefault(c => c.Platform == platform && c.IsConfigured);
                if (!applyActive && replacement is not null)
                {
                    throw new InvalidOperationException("Активный канал изменился во время сохранения. Повторите сохранение.");
                }

                finalActive = replacement?.ChannelId;
            }

            var initialNext = _initialPreselectedNext.GetValueOrDefault(platform);
            var draftNext = _draftPreselectedNext.GetValueOrDefault(platform);
            var nextChangedInDraft = !string.Equals(initialNext, draftNext, StringComparison.Ordinal);
            var finalNext = nextChangedInDraft
                ? draftNext
                : (livePlatform is not null ? livePlatform.PreselectedNextChannelId : draftNext);

            if (!string.IsNullOrWhiteSpace(finalNext)
                && !target.Channels.Any(c => c.Platform == platform && c.IsConfigured && c.ChannelId == finalNext))
            {
                finalNext = null;
            }

            existingPlatforms[platform] = new()
            {
                Platform = platform,
                ActiveChannelId = finalActive,
                SwitchMode = mode,
                PreselectedNextChannelId = finalNext,
            };
        }

        target.Platforms = [.. existingPlatforms.Values];
    }

    private static void ClearRoleFields(ChannelCatalogEntry entry, PlatformAuthRole role)
    {
        if (role == PlatformAuthRole.Bot)
        {
            entry.BotAccountId = null;
            entry.BotContextId = AuthContextIds.Default;
            entry.BotVerifiedSubjectId = null;
        }
        else
        {
            entry.BroadcasterAccountId = null;
            entry.BroadcasterContextId = AuthContextIds.Default;
            entry.BroadcasterVerifiedSubjectId = null;
        }
    }

    internal IReadOnlyList<ChannelCatalogEntry> GetPendingActiveChanges(ChannelsSettings target)
    {
        var editedPlatforms = _draftActiveChannels
            .Where(draft => draft.Value != _initialActiveChannels.GetValueOrDefault(draft.Key))
            .Select(static draft => draft.Key)
            .Union(_removedChannels.Select(static key => key.Platform))
            .ToArray();
        var activeBefore = editedPlatforms.ToDictionary(platform => platform, platform => GetActiveEntry(target, platform)?.Key);
        ApplyTo(target);

        var changes = new List<ChannelCatalogEntry>();
        foreach (var platform in editedPlatforms)
        {
            if (GetActiveEntry(target, platform) is { } activeAfter && activeAfter.Key != activeBefore[platform])
            {
                changes.Add(activeAfter);
            }
        }

        return changes;
    }

    private static ChannelCatalogEntry? GetActiveEntry(ChannelsSettings settings, StreamingPlatform platform)
    {
        var activeId = settings.Platforms.FirstOrDefault(routing => routing.Platform == platform)?.ActiveChannelId;
        var entries = settings.Channels.Where(entry => entry.Platform == platform && entry.IsConfigured);
        return entries.FirstOrDefault(entry => entry.ChannelId == activeId) ?? entries.FirstOrDefault();
    }

    internal void AcceptActiveSwitch(ChannelKey active)
    {
        _initialActiveChannels[active.Platform] = active.ChannelId;
        _allChannels.FirstOrDefault(item => item.Platform == active.Platform && item.ChannelId == active.ChannelId)?.AcceptEdits();
    }

    internal void AcceptSavedCatalog(ChannelsSettings saved)
    {
        _removedChannels.Clear();
        _initialSwitchModes.Clear();
        _initialActiveChannels.Clear();
        _draftActiveChannels.Clear();
        _initialPreselectedNext.Clear();
        _draftPreselectedNext.Clear();
        _switchModes.Clear();

        foreach (var routing in saved.Platforms)
        {
            _initialActiveChannels[routing.Platform] = _draftActiveChannels[routing.Platform] = routing.ActiveChannelId;
            _initialPreselectedNext[routing.Platform] = _draftPreselectedNext[routing.Platform] = routing.PreselectedNextChannelId;
            _initialSwitchModes[routing.Platform] = _switchModes[routing.Platform] = routing.SwitchMode;
        }

        foreach (var item in _allChannels)
        {
            item.AcceptEdits();
            item.IsActive = GetActiveEntry(saved, item.Platform)?.ChannelId == item.ChannelId;
        }

        RefreshPreselectedNextOptions();
        RefreshPreselectedNextFlags(SelectedPlatform);
        OnPropertyChanged(nameof(SelectedSwitchModeOption));
        OnPropertyChanged(nameof(IsPreselectedNextMode));
        OnPropertyChanged(nameof(SelectedSwitchModeDescription));
    }

    public string? ValidateAssignments()
    {
        foreach (var channel in _allChannels.Where(channel => channel.Platform == SelectedPlatform))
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
        var draft = _draftGeneration;
        void Report(string message, StatusSeverity severity)
        {
            if (draft == _draftGeneration && SelectedPlatform == platform)
            {
                SetNotice(message, severity);
            }
        }

        await AuthorizeAccountAsync(platform, PlatformAuthRole.Bot, Report, useDefaultContext: true);
    }

    [RelayCommand(CanExecute = nameof(CanAuthorizeOwnChannel))]
    private async Task AuthorizeOwnChannelAsync()
    {
        var platform = SelectedPlatform;
        var draft = _draftGeneration;
        StatusNotice = null;
        var account = await AuthorizeAccountAsync(platform, PlatformAuthRole.Broadcaster, SetNotice);
        if (account is null || draft != _draftGeneration)
        {
            return;
        }

        var item = AddOrSelectChannel(account.OwnChannel);
        var role = item.Roles.Single(candidate => candidate.Role == PlatformAuthRole.Broadcaster);
        role.Assign(account.OwnChannel.Channel.ChannelId, account.ContextId);
        SyncRoleAssignmentCache(item);
        await VerifyAccessAsync(item, role, CancellationToken.None);
    }

    private async Task AuthorizeRoleAsync(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role)
    {
        var selectedAccountId = role.AccountId;
        var selectedContextId = role.ContextId;
        var account = await AuthorizeAccountAsync(item.Platform, role.Role, role.SetStatus);
        if (account is null || !_allChannels.Contains(item)
            || selectedAccountId != role.AccountId
            || (!string.IsNullOrEmpty(selectedContextId) && selectedContextId != role.ContextId))
        {
            return;
        }

        role.Assign(account.OwnChannel.Channel.ChannelId, account.ContextId);
        SyncRoleAssignmentCache(item);
        await VerifyAccessAsync(item, role, CancellationToken.None);
    }

    private async Task<AuthorizedAccount?> AuthorizeAccountAsync(
        StreamingPlatform platform, PlatformAuthRole role, Action<string, StatusSeverity> report, bool useDefaultContext = false)
    {
        if (IsAuthorizingAccount)
        {
            report("Дождитесь завершения текущего входа.", StatusSeverity.Info);
            return null;
        }

        if (_unsavedCredentialChecks.TryGetValue(platform, out var check) && check() is { } unsavedWarning)
        {
            report(unsavedWarning, StatusSeverity.Warning);
            return null;
        }

        if (!_accountLogins.TryGetValue(platform, out var login))
        {
            return null;
        }

        IsAuthorizingAccount = true;
        report("Ожидаем вход на площадке…", StatusSeverity.Info);
        _logger?.ChannelAuthorizationStarted(platform, role);
        try
        {
            var result = await login.AuthorizeAsync(
                new(
                    [role],
                    null,
                    null,
                    [],
                    false,
                    ForceDefaultContext: useDefaultContext,
                    PreferDefaultContextWhenEmpty: useDefaultContext),
                CancellationToken.None);
            var grant = result.ChangedAuthorizations.FirstOrDefault(g => g.Role == role)
                ?? (result.ChangedAuthorizations.Count > 0 ? result.ChangedAuthorizations[0] : null);
            if (grant is null || string.IsNullOrWhiteSpace(grant.SubjectId))
            {
                report(result.Message, result.Severity);
                _logger?.ChannelAuthorizationIncomplete(platform, role);
                return null;
            }

            var persisted = _accountDirectories.GetValueOrDefault(platform)?.VerifyPersistedAuthorization(
                grant.Role, grant.ContextId, grant.SubjectId) ?? true;
            if (!persisted)
            {
                report("Аккаунт действует до перезапуска. Записать авторизацию в файл не удалось.", StatusSeverity.Warning);
                _logger?.ChannelAuthorizationIncomplete(platform, role);
                return null;
            }

            var display = grant.DisplayLabel ?? grant.Label;
            var ownChannel = result.OwnChannel ?? new ResolvedChannelIdentity(
                new(platform, grant.SubjectId), display, display, string.Empty);
            report($"Аккаунт «{ownChannel.DisplayName}» подключён.", StatusSeverity.Success);
            RefreshAccountOptions(platform);
            AccountsChanged?.Invoke(this, platform);
            if (_eventBus is not null)
            {
                await _eventBus.PublishAsync(
                    new PlatformAuthorizationRefreshed(platform, role, grant.ContextId),
                    CancellationToken.None);
            }

            return new(grant.ContextId, ownChannel);
        }
        catch (OperationCanceledException)
        {
            report("Вход отменён.", StatusSeverity.Info);
            return null;
        }
        catch (Exception exception)
        {
            _logger?.ChannelAuthorizationFailed(platform, role, exception.GetType().Name);
            report($"Не удалось подключить аккаунт. {StreamingErrorMessages.SafeMessage(exception)}", StatusSeverity.Error);
            return null;
        }
        finally
        {
            IsAuthorizingAccount = false;
        }
    }

    private void SetNotice(string message, StatusSeverity severity)
    {
        StatusNoticeSeverity = severity;
        StatusNotice = message;
    }

    private sealed record AuthorizedAccount(string ContextId, ResolvedChannelIdentity OwnChannel);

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
            var contextId = (ListAccounts(targetPlatform) ?? [])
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
        var existing = _allChannels.FirstOrDefault(candidate => candidate.Platform == platform && candidate.ChannelId == channelId);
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
        PreFillSignedInAccounts(entry, platform, channelId);

        var isFirstForPlatform = !_allChannels.Any(c => c.Platform == platform);
        if (isFirstForPlatform)
        {
            _draftActiveChannels[platform] = channelId;
        }

        var vm = CreateChannelItem(entry, isFirstForPlatform, isNew: true);
        _removedChannels.Remove(entry.Key);
        _allChannels.Add(vm);
        SyncRoleAssignmentCache(vm);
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

    private Task VerifyAccessAsync(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role) =>
        VerifyAccessAsync(item, role, CancellationToken.None, manageRoleCts: true);

    private async Task VerifyAccessAsync(
        ChannelCatalogItemViewModel item,
        ChannelAccountRoleViewModel role,
        CancellationToken ct,
        bool manageRoleCts = true)
    {
        var key = new RoleVerifyKey(item.Platform, item.ChannelId, role.Role);
        if (manageRoleCts)
        {
            CancelRoleVerification(key);
        }

        if (string.IsNullOrWhiteSpace(role.AccountId))
        {
            role.SetStatus("Сначала выберите или подключите аккаунт.", StatusSeverity.Warning);
            return;
        }

        if (!_adapters.TryGetValue(item.Platform, out var adapter))
        {
            role.SetStatus("Адаптер площадки не зарегистрирован.", StatusSeverity.Error);
            return;
        }

        var contextId = role.ContextId;
        var accountId = role.AccountId;
        var previous = _activeRoleVerifications.GetValueOrDefault(role);
        var attempt = previous is not null && previous.ContextId == contextId && previous.AccountId == accountId
            ? previous with { }
            : new RoleVerificationAttempt(contextId, accountId, role.Status, role.StatusSeverity);
        _activeRoleVerifications[role] = attempt;
        role.IsBusy = true;
        role.SetStatus("Проверяем доступ…", StatusSeverity.Info);
        _logger?.ChannelRoleVerificationStarted(role.Role, item.ChannelId, item.Platform);
        try
        {
            ChannelAccessVerification result;
            try
            {
                result = await adapter.VerifyChannelAccessAsync(new(item.Platform, item.ChannelId), role.Role, contextId, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result = new(false, null, "Проверка отменена.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger?.ChannelRoleVerificationFailed(role.Role, item.ChannelId, item.Platform, exception.GetType().Name);
                result = new(false, null, StreamingErrorMessages.SafeMessage(exception));
            }

            ct.ThrowIfCancellationRequested();
            if (_disposed || !CanApplyResult())
            {
                return;
            }

            if (!result.IsAllowed || string.IsNullOrWhiteSpace(result.SubjectId) || accountId != result.SubjectId)
            {
                _logger?.ChannelRoleVerificationDenied(role.Role, item.ChannelId, item.Platform);
            }

            role.SetVerification(result);
            OnPropertyChanged(nameof(HasPendingRoleVerification));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (CanApplyResult())
            {
                role.SetStatus(attempt.PreviousStatus, attempt.PreviousSeverity);
            }

            throw;
        }
        finally
        {
            if (IsCurrentAttempt())
            {
                _activeRoleVerifications.Remove(role);
                role.IsBusy = false;
            }
        }

        bool IsCurrentAttempt() => ReferenceEquals(_activeRoleVerifications.GetValueOrDefault(role), attempt);

        bool CanApplyResult() =>
            IsCurrentAttempt() && _allChannels.Contains(item) && contextId == role.ContextId && accountId == role.AccountId;
    }

    private async Task SetActiveAsync(ChannelCatalogItemViewModel item)
    {
        FlushPendingEdits();
        if (_switchCoordinator is not null)
        {
            var result = await _switchCoordinator.SwitchCatalogChannelAsync(item.ToEntry(), CancellationToken.None);
            if (!result.Succeeded)
            {
                SetNotice(result.ErrorMessage ?? "Не удалось переключить активный канал.", StatusSeverity.Warning);
                return;
            }

            AcceptActiveSwitch(new(item.Platform, item.ChannelId));
        }

        _draftActiveChannels[item.Platform] = item.ChannelId;
        if (_draftPreselectedNext.GetValueOrDefault(item.Platform) == item.ChannelId)
        {
            _draftPreselectedNext[item.Platform] = null;
        }

        foreach (var candidate in _allChannels.Where(c => c.Platform == item.Platform))
        {
            candidate.IsActive = ReferenceEquals(candidate, item);
        }

        RefreshPreselectedNextFlags(item.Platform);
        CommitCatalogChange(applyActive: _switchCoordinator is null, changedPlatform: item.Platform);
    }

    private async Task RemoveChannelAsync(ChannelCatalogItemViewModel item)
    {
        if (_dialogService is not null)
        {
            var isActive = string.Equals(_draftActiveChannels.GetValueOrDefault(item.Platform), item.ChannelId, StringComparison.Ordinal);
            var prompt = isActive
                ? $"Удалить активный канал «{item.DisplayName}»?\n\nОн исчезнет из каталога, а его роли и привязка OBS будут сброшены."
                : $"Удалить канал «{item.DisplayName}» из каталога?\n\nЕго роли и привязка OBS будут сброшены.";
            if (!_dialogService.ConfirmWarning("Удаление канала", prompt))
            {
                return;
            }
        }

        FlushPendingEdits();
        CancelChannelVerifications(item.Platform, item.ChannelId);
        CancelCopyFeedback(new(item.Platform, item.ChannelId));
        var wasActive = string.Equals(_draftActiveChannels.GetValueOrDefault(item.Platform), item.ChannelId, StringComparison.Ordinal);
        var next = wasActive
            ? _allChannels.FirstOrDefault(c => c.Platform == item.Platform && !ReferenceEquals(c, item))
            : null;
        var switchedViaCoordinator = false;
        if (wasActive && _switchCoordinator is not null)
        {
            if (next is not null)
            {
                var result = await _switchCoordinator.SwitchCatalogChannelAsync(next.ToEntry(), CancellationToken.None);
                if (!result.Succeeded)
                {
                    SetNotice(result.ErrorMessage ?? "Не удалось переключить активный канал.", StatusSeverity.Warning);
                    return;
                }

                switchedViaCoordinator = true;
                AcceptActiveSwitch(new(next.Platform, next.ChannelId));
            }
            else
            {
                await _switchCoordinator.ClearActiveChannelAsync(item.Platform, CancellationToken.None);
                switchedViaCoordinator = true;
                _initialActiveChannels[item.Platform] = null;
                _initialPreselectedNext[item.Platform] = null;
            }
        }

        _allChannels.Remove(item);
        _lastRoleAssignments.Remove(new(item.Platform, item.ChannelId, PlatformAuthRole.Bot));
        _lastRoleAssignments.Remove(new(item.Platform, item.ChannelId, PlatformAuthRole.Broadcaster));
        if (!item.IsNew)
        {
            _removedChannels.Add(new(item.Platform, item.ChannelId));
        }

        if (_draftPreselectedNext.GetValueOrDefault(item.Platform) == item.ChannelId)
        {
            _draftPreselectedNext[item.Platform] = null;
        }

        if (wasActive)
        {
            _draftActiveChannels[item.Platform] = next?.ChannelId;
            if (next is not null)
            {
                next.IsActive = true;
            }
        }

        RefreshPlatformView();
        CommitCatalogChange(applyActive: !switchedViaCoordinator, changedPlatform: item.Platform);
    }

    private void RefreshPlatformView()
    {
        var selectedId = SelectedChannel?.Platform == SelectedPlatform ? SelectedChannel.ChannelId : null;
        VisibleChannels.Clear();
        foreach (var item in _allChannels.Where(c => c.Platform == SelectedPlatform))
        {
            VisibleChannels.Add(item);
        }

        RefreshAccountOptions(SelectedPlatform);
        RefreshPreselectedNextOptions();
        RefreshPreselectedNextFlags(SelectedPlatform);
        SelectedChannel = VisibleChannels.FirstOrDefault(channel => channel.ChannelId == selectedId)
            ?? VisibleChannels.FirstOrDefault(channel => channel.IsActive)
            ?? VisibleChannels.FirstOrDefault();
        RefreshObsOutputDuplicateWarnings(SelectedPlatform);
        OnPropertyChanged(nameof(HasChannels));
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
            && _switchModes.GetValueOrDefault(platform, ChannelSwitchMode.Manual) == ChannelSwitchMode.PreselectedNext;
        var nextId = _draftPreselectedNext.GetValueOrDefault(platform);
        foreach (var item in _allChannels.Where(c => c.Platform == platform))
        {
            item.IsPreselectedNext = isPreselectedMode
                && !item.IsActive
                && string.Equals(item.ChannelId, nextId, StringComparison.Ordinal);
        }
    }

    private void RefreshPreselectedNextOptions()
    {
        List<PreselectedNextChannelOption> options = [new(null, "Не выбран")];
        var active = _draftActiveChannels.GetValueOrDefault(SelectedPlatform);
        foreach (var item in _allChannels.Where(c => c.Platform == SelectedPlatform && c.ChannelId != active))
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

    private void PreFillSignedInAccounts(ChannelCatalogEntry entry, StreamingPlatform platform, string channelId)
    {
        var accounts = ListAccounts(platform);
        if (accounts is not { Count: > 0 })
        {
            return;
        }

        if (FindPreferredGrant(accounts, PlatformAuthRole.Bot, channelId) is { } bot)
        {
            entry.BotAccountId = bot.AccountId;
            entry.BotContextId = AuthContextIds.Normalize(bot.ContextId);
        }

        if (FindPreferredGrant(accounts, PlatformAuthRole.Broadcaster, channelId) is { } broadcaster)
        {
            entry.BroadcasterAccountId = broadcaster.AccountId;
            entry.BroadcasterContextId = AuthContextIds.Normalize(broadcaster.ContextId);
        }
    }

    private static (string AccountId, string ContextId)? FindPreferredGrant(
        IReadOnlyList<PlatformAccount> accounts,
        PlatformAuthRole role,
        string channelId)
    {
        var candidates = accounts
            .SelectMany(account => account.Authorizations
                .Where(grant => grant.Role == role && grant.HasToken)
                .Select(grant => (AccountId: account.Key.AccountId, grant.ContextId, grant.IsDefault)))
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.AccountId))
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        if (role == PlatformAuthRole.Broadcaster)
        {
            var matched = candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.AccountId, channelId, StringComparison.Ordinal));
            return string.IsNullOrWhiteSpace(matched.AccountId)
                ? null
                : (matched.AccountId, matched.ContextId);
        }

        var chosen = candidates.FirstOrDefault(static candidate => candidate.IsDefault);
        if (string.IsNullOrWhiteSpace(chosen.AccountId))
        {
            chosen = candidates[0];
        }

        return (chosen.AccountId, chosen.ContextId);
    }

    private IReadOnlyList<PlatformAccount>? ListAccounts(StreamingPlatform platform)
    {
        var accounts = _adapters.GetValueOrDefault(platform)?.ListAccounts()
            ?? _accountDirectories.GetValueOrDefault(platform)?.ListAccounts();
        return accounts?.Where(account => account.Key.Platform == platform).ToArray();
    }

    internal void RefreshAccountOptions(StreamingPlatform platform)
    {
        var accounts = ListAccounts(platform);
        var canAuthorize = CanAuthorizeAccount(platform);
        var canVerify = _adapters.ContainsKey(platform);
        foreach (var item in _allChannels.Where(item => item.Platform == platform))
        {
            foreach (var role in item.Roles)
            {
                role.RefreshAccounts(accounts, canAuthorize, canVerify);
            }

            SyncRoleAssignmentCache(item);
        }
    }

    public void FlushPendingEdits()
    {
        if (_disposed || _pendingCommitPlatform is not { } platform)
        {
            return;
        }

        CommitCatalogChange(applyActive: false, changedPlatform: platform);
    }

    private ChannelCatalogItemViewModel CreateChannelItem(ChannelCatalogEntry entry, bool isActive, bool isNew)
    {
        ChannelCatalogItemViewModel? created = null;
        created = new ChannelCatalogItemViewModel(
            entry,
            isActive,
            HasCapability(entry.Platform, PlatformCapabilities.BackgroundStreamMonitoring),
            () => OnChannelEdited(created!),
            VerifyAccessAsync,
            AuthorizeRoleAsync,
            SetActiveAsync,
            RemoveChannelAsync,
            () => OnChannelTextEdited(created!),
            CopyChannelId)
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

        foreach (var role in item.Roles)
        {
            var key = new RoleVerifyKey(item.Platform, item.ChannelId, role.Role);
            var current = (role.AccountId, role.ContextId, role.HasRoleGrant);
            if (!_lastRoleAssignments.TryGetValue(key, out var previous) || previous != current)
            {
                _lastRoleAssignments[key] = current;
                if (!role.HasAssignedAccount)
                {
                    CancelRoleVerification(key);
                }
                else if (!App.IsHeadless && role.HasRoleGrant && role.NeedsVerification && _adapters.ContainsKey(item.Platform))
                {
                    ScheduleAutoRoleVerification(item, role);
                }
            }
        }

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
            RefreshObsOutputDuplicateWarnings(SelectedPlatform);
            RefreshPreselectedNextOptions();
        }

        ScheduleTextCommit(item.Platform);
    }

    private void ScheduleTextCommit(StreamingPlatform platform)
    {
        if (_disposed)
        {
            return;
        }

        StopTextDebounce();
        SetPendingCommitPlatform(platform);
        if (_textEditDebounceDelay <= TimeSpan.Zero)
        {
            FlushPendingEdits();
            return;
        }

        if (_textEditTimer is not null)
        {
            _textEditTimer.Start();
            return;
        }

        var cts = new CancellationTokenSource();
        _textEditDelayCts = cts;
        _ = UiAsync.RunGuardedAsync(async () =>
        {
            await Task.Delay(_textEditDebounceDelay, _timeProvider, cts.Token);
            if (!cts.IsCancellationRequested && !_disposed)
            {
                FlushPendingEdits();
            }
        }, exception => _logger?.LogWarning(exception, "Ошибка автосохранения каталога каналов"));
    }

    private void StopTextDebounce()
    {
        _textEditTimer?.Stop();
        var cts = _textEditDelayCts;
        _textEditDelayCts = null;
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

    private void ClearPendingCommit()
    {
        _pendingApplyActive = false;
        SetPendingCommitPlatform(null);
    }

    private void SetPendingCommitPlatform(StreamingPlatform? platform)
    {
        var wasPending = HasPendingEdits;
        _pendingCommitPlatform = platform;
        if (wasPending != HasPendingEdits)
        {
            OnPropertyChanged(nameof(HasPendingEdits));
        }
    }

    private void SyncRoleAssignmentCache(ChannelCatalogItemViewModel item)
    {
        foreach (var role in item.Roles)
        {
            _lastRoleAssignments[new(item.Platform, item.ChannelId, role.Role)] = (role.AccountId, role.ContextId, role.HasRoleGrant);
        }
    }

    private void ScheduleAutoRoleVerification(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role)
    {
        var key = new RoleVerifyKey(item.Platform, item.ChannelId, role.Role);
        CancelRoleVerification(key);
        var cts = new CancellationTokenSource();
        _roleVerifyCts[key] = cts;
        var accountId = role.AccountId;
        var contextId = role.ContextId;

        async Task RunAutoVerifyAsync()
        {
            if (cts.IsCancellationRequested || _disposed)
            {
                return;
            }

            if (!_allChannels.Contains(item) || role.AccountId != accountId || role.ContextId != contextId || !role.HasRoleGrant)
            {
                return;
            }

            try
            {
                await VerifyAccessAsync(item, role, cts.Token, manageRoleCts: false);
            }
            finally
            {
                if (_roleVerifyCts.TryGetValue(key, out var active) && ReferenceEquals(active, cts))
                {
                    _roleVerifyCts.Remove(key);
                }

                cts.Dispose();
            }
        }

        if (_uiDispatcher is not null)
        {
            var delay = _autoVerifyDelay > TimeSpan.Zero ? _autoVerifyDelay : TimeSpan.FromMilliseconds(1);
            IUiTimer? timer = null;
            timer = _uiDispatcher.CreateTimer(delay, () =>
            {
                timer?.Stop();
                if (_roleVerifyTimers.TryGetValue(key, out var currentTimer) && ReferenceEquals(currentTimer, timer))
                {
                    _roleVerifyTimers.Remove(key);
                }

                _ = UiAsync.RunGuardedAsync(
                    RunAutoVerifyAsync,
                    exception => _logger?.LogWarning(exception, "Ошибка автопроверки роли {Role} на канале {ChannelId}", role.Role, item.ChannelId));
            });
            _roleVerifyTimers[key] = timer;
            timer.Start();
            return;
        }

        _ = UiAsync.RunGuardedAsync(async () =>
        {
            if (_autoVerifyDelay > TimeSpan.Zero)
            {
                await Task.Delay(_autoVerifyDelay, _timeProvider, cts.Token);
            }

            await RunAutoVerifyAsync();
        }, exception => _logger?.LogWarning(exception, "Ошибка автопроверки роли {Role} на канале {ChannelId}", role.Role, item.ChannelId));
    }

    private void CancelRoleVerification(RoleVerifyKey key)
    {
        if (_roleVerifyTimers.Remove(key, out var timer))
        {
            timer.Stop();
        }

        if (_roleVerifyCts.Remove(key, out var cts))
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

    private void CancelChannelVerifications(StreamingPlatform platform, string channelId)
    {
        CancelRoleVerification(new(platform, channelId, PlatformAuthRole.Bot));
        CancelRoleVerification(new(platform, channelId, PlatformAuthRole.Broadcaster));
    }

    private void CancelAllRoleVerifications()
    {
        foreach (var timer in _roleVerifyTimers.Values)
        {
            timer.Stop();
        }

        _roleVerifyTimers.Clear();
        foreach (var cts in _roleVerifyCts.Values)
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

        _roleVerifyCts.Clear();
    }

    private void CopyChannelId(ChannelCatalogItemViewModel item)
    {
        if (_disposed || _clipboard is null || !_clipboard.TrySetText(item.ChannelId))
        {
            return;
        }

        var key = new ChannelKey(item.Platform, item.ChannelId);
        CancelCopyFeedback(key);
        item.IsIdCopied = true;

        if (_uiDispatcher is not null)
        {
            IUiTimer? timer = null;
            timer = _uiDispatcher.CreateTimer(TimeSpan.FromSeconds(2), () =>
            {
                timer?.Stop();
                if (_copyFeedbackTimers.TryGetValue(key, out var active) && ReferenceEquals(active, timer))
                {
                    _copyFeedbackTimers.Remove(key);
                }

                item.IsIdCopied = false;
            });
            _copyFeedbackTimers[key] = timer;
            timer.Start();
            return;
        }

        var cts = new CancellationTokenSource();
        _copyFeedbackCts[key] = cts;
        _ = UiAsync.RunGuardedAsync(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _timeProvider, cts.Token);
            if (!cts.IsCancellationRequested && !_disposed)
            {
                item.IsIdCopied = false;
            }
        }, exception => _logger?.LogDebug(exception, "Ошибка сброса индикатора копирования ID канала"));
    }

    private void CancelCopyFeedback(ChannelKey key)
    {
        if (_copyFeedbackTimers.Remove(key, out var timer))
        {
            timer.Stop();
        }

        if (_copyFeedbackCts.Remove(key, out var cts))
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

    private void CancelAllCopyFeedback()
    {
        foreach (var timer in _copyFeedbackTimers.Values)
        {
            timer.Stop();
        }

        _copyFeedbackTimers.Clear();
        foreach (var cts in _copyFeedbackCts.Values)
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

        _copyFeedbackCts.Clear();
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
        StopTextDebounce();
        _pendingApplyActive |= applyActive;
        SetPendingCommitPlatform(changedPlatform);
        if (StatusNotice == writeFailed)
        {
            StatusNotice = null;
        }

        RefreshObsOutputDuplicateWarnings(SelectedPlatform);
        RefreshValidationNotice();
        RefreshPreselectedNextOptions();
        bool written;
        try
        {
            written = _catalogStore.Mutate(settings => ApplyTo(settings, _pendingApplyActive));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            written = false;
        }

        if (written)
        {
            AcceptSavedCatalog(_catalogStore.Load());
            ClearPendingCommit();
        }
        else
        {
            SetNotice(writeFailed, StatusSeverity.Warning);
        }

        OnPropertyChanged(nameof(HasPendingRoleVerification));
        Edited?.Invoke(this, EventArgs.Empty);
        if (_activeChannelChecks == 0)
        {
            CatalogStateChanged?.Invoke(changedPlatform);
        }
    }

    public string BuildCheckFingerprint(StreamingPlatform platform)
    {
        var builder = new StringBuilder();
        builder.Append(platform).Append('|')
            .Append((int)_switchModes.GetValueOrDefault(platform, ChannelSwitchMode.Manual)).Append('|')
            .Append(_draftActiveChannels.GetValueOrDefault(platform) ?? string.Empty).Append('|')
            .Append(_draftPreselectedNext.GetValueOrDefault(platform) ?? string.Empty).Append('|');

        foreach (var channel in _allChannels.Where(c => c.Platform == platform).OrderBy(c => c.ChannelId, StringComparer.Ordinal))
        {
            builder.Append(channel.ChannelId).Append(':')
                .Append(channel.DisplayName).Append(':')
                .Append(channel.Handle).Append(':')
                .Append(channel.MonitoringEnabled).Append(':')
                .Append(channel.ObsOutputName).Append(':');
            foreach (var role in channel.Roles.OrderBy(static r => (int)r.Role))
            {
                builder.Append((int)role.Role).Append(':')
                    .Append(role.AccountId ?? string.Empty).Append(':')
                    .Append(role.ContextId).Append(':')
                    .Append(role.HasRoleGrant).Append(':')
                    .Append(role.NeedsVerification).Append(':');
            }
            builder.Append(';');
        }

        var accounts = ListAccounts(platform) ?? [];
        foreach (var account in accounts.OrderBy(static a => a.Key.AccountId, StringComparer.Ordinal))
        {
            builder.Append(account.Key.AccountId).Append(':');
            foreach (var auth in account.Authorizations.OrderBy(static a => (int)a.Role).ThenBy(static a => a.ContextId, StringComparer.Ordinal))
            {
                builder.Append((int)auth.Role).Append(':').Append(auth.ContextId).Append(':').Append(auth.HasToken).Append(':');
            }
            builder.Append(';');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash);
    }

    public async Task<MultistreamStepCheckState> CheckPlatformChannelsAsync(
        StreamingPlatform platform,
        bool force,
        Action<int, int, string>? reportProgress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var checkedAt = _timeProvider.GetUtcNow();
        var channels = _allChannels.Where(c => c.Platform == platform).ToArray();
        if (channels.Length == 0)
        {
            return MultistreamStepCheckState.Neutral(
                "Каналы не добавлены",
                "Добавьте хотя бы один канал на этой площадке.",
                checkedAt);
        }

        var errors = new List<string>();
        var warnings = new List<string>();
        var verifiedCount = 0;
        var skippedQuotaCount = 0;
        var verifiedAnyNow = false;
        var started = 0;

        _activeChannelChecks++;
        try
        {
            foreach (var channel in channels)
            {
                ct.ThrowIfCancellationRequested();
                reportProgress?.Invoke(started++, channels.Length, $"Проверяем канал «{channel.DisplayName}»");
                if (!string.IsNullOrWhiteSpace(channel.ObsOutputDuplicateWarning))
                {
                    warnings.Add($"Канал «{channel.DisplayName}»: {channel.ObsOutputDuplicateWarning}");
                }

                foreach (var role in channel.Roles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!role.HasAssignedAccount)
                    {
                        if (role.Role == PlatformAuthRole.Bot && role.CanManageAccount)
                        {
                            warnings.Add($"Канал «{channel.DisplayName}»: не назначен аккаунт бота.");
                        }

                        continue;
                    }

                    if (role.NeedsRoleGrant)
                    {
                        errors.Add($"Канал «{channel.DisplayName}» ({role.Title}): {role.Status}");
                        continue;
                    }

                    if (platform == StreamingPlatform.YouTube && !force && !role.NeedsVerification)
                    {
                        verifiedCount++;
                        skippedQuotaCount++;
                        continue;
                    }

                    if (!_adapters.ContainsKey(platform))
                    {
                        continue;
                    }

                    var neededBefore = role.NeedsVerification;
                    await VerifyAccessAsync(channel, role, ct);
                    ct.ThrowIfCancellationRequested();

                    if (role.NeedsVerification)
                    {
                        errors.Add($"Канал «{channel.DisplayName}» ({role.Title}): {role.Status}");
                    }
                    else
                    {
                        verifiedCount++;
                        if (neededBefore)
                        {
                            verifiedAnyNow = true;
                        }
                    }
                }
            }
        }
        finally
        {
            _activeChannelChecks--;
        }

        if (verifiedAnyNow)
        {
            CatalogStateChanged?.Invoke(platform);
        }

        if (errors.Count > 0)
        {
            var details = string.Join("\n", errors.Concat(warnings).Distinct(StringComparer.Ordinal));
            return MultistreamStepCheckState.Error("Доступ к каналам требует проверки", details, checkedAt);
        }

        if (warnings.Count > 0)
        {
            var details = string.Join("\n", warnings.Distinct(StringComparer.Ordinal));
            return MultistreamStepCheckState.Warning("Есть незавершённые настройки каналов", details, checkedAt);
        }

        var readyDetails = $"Каналов: {channels.Length}, подтверждено ролей: {verifiedCount}.";
        if (skippedQuotaCount > 0)
        {
            readyDetails += $" Ранее проверенные роли YouTube ({skippedQuotaCount}) пропущены для экономии квоты.";
        }

        return MultistreamStepCheckState.Ready("Каналы и роли готовы", readyDetails, checkedAt);
    }

    private readonly record struct RoleVerifyKey(StreamingPlatform Platform, string ChannelId, PlatformAuthRole Role);

    private sealed record RoleVerificationAttempt(string ContextId, string? AccountId, string PreviousStatus, StatusSeverity PreviousSeverity);

    private void RefreshObsOutputDuplicateWarnings(StreamingPlatform platform)
    {
        var platformChannels = _allChannels.Where(channel => channel.Platform == platform).ToArray();
        foreach (var channel in platformChannels)
        {
            var duplicate = platformChannels.FirstOrDefault(other =>
                !ReferenceEquals(channel, other)
                && ObsOutputNames.AreEquivalent(channel.ObsOutputName, other.ObsOutputName));
            channel.ObsOutputDuplicateWarning = duplicate is not null
                ? $"Выход OBS уже привязан к каналу «{duplicate.DisplayName}» – при старте этого выхода сработает первый канал по списку."
                : null;
        }
    }
}

public sealed record ChannelCardStatus(
    string BroadcastText,
    StatusSeverity BroadcastSeverity,
    string? BroadcastDetails,
    string ChatText,
    StatusSeverity ChatSeverity);

public sealed partial class ChannelCatalogItemViewModel : ObservableObject
{
    private readonly Action _onEdited;
    private readonly Action _onTextEdited;
    private readonly Func<ChannelCatalogItemViewModel, Task> _setActive;
    private readonly Func<ChannelCatalogItemViewModel, Task> _remove;
    private readonly Action<ChannelCatalogItemViewModel>? _copyChannelId;
    private readonly List<string> _aliases;
    private readonly Dictionary<string, string> _parameters;
    private readonly string _channelUrl;
    private string _savedDisplayName;
    private string _savedHandle;
    private bool _savedMonitoring;
    private string _savedObsOutputName;
    private bool _suppressTextDebounce;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private string _displayName;

    [ObservableProperty]
    private string _handle;

    [ObservableProperty]
    private bool _monitoringEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasObsOutput), nameof(AutomationSummary))]
    private string _obsOutputName;

    [ObservableProperty]
    private string? _obsOutputDuplicateWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private bool _isPreselectedNext;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private ChannelCardStatus _runtimeStatus = new("Статус эфира неизвестен", StatusSeverity.Info, null, "Чат: не подключён", StatusSeverity.None);

    [ObservableProperty]
    private bool _isIdCopied;

    public ChannelCatalogItemViewModel(
        ChannelCatalogEntry entry,
        bool isActive,
        bool supportsMonitoring,
        Action onEdited,
        Func<ChannelCatalogItemViewModel, ChannelAccountRoleViewModel, Task> verifyAsync,
        Func<ChannelCatalogItemViewModel, ChannelAccountRoleViewModel, Task> authorizeAsync,
        Func<ChannelCatalogItemViewModel, Task> setActive,
        Func<ChannelCatalogItemViewModel, Task> remove,
        Action? onTextEdited = null,
        Action<ChannelCatalogItemViewModel>? copyChannelId = null)
    {
        Platform = entry.Platform;
        ChannelId = entry.ChannelId;
        SupportsMonitoring = supportsMonitoring;
        _channelUrl = entry.ChannelUrl;
        _aliases = [.. entry.KnownAliases];
        _parameters = new(entry.Parameters, StringComparer.Ordinal);
        _onEdited = onEdited;
        _onTextEdited = onTextEdited ?? onEdited;
        _setActive = setActive;
        _remove = remove;
        _copyChannelId = copyChannelId;

        _displayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.ChannelId : entry.DisplayName;
        _handle = entry.Handle;
        _monitoringEnabled = entry.MonitoringEnabled;
        _obsOutputName = entry.ObsOutputName ?? string.Empty;
        _savedDisplayName = _displayName;
        _savedHandle = _handle;
        _savedMonitoring = _monitoringEnabled;
        _savedObsOutputName = _obsOutputName;
        _isActive = isActive;
        Roles =
        [
            new(entry, PlatformAuthRole.Bot, onEdited, role => verifyAsync(this, role), role => authorizeAsync(this, role)),
            new(entry, PlatformAuthRole.Broadcaster, onEdited, role => verifyAsync(this, role), role => authorizeAsync(this, role)),
        ];
        foreach (var role in Roles)
        {
            role.PropertyChanged += (_, _) => NotifyRoleSummaries();
        }
    }

    public StreamingPlatform Platform { get; }

    public string ChannelId { get; }

    public bool SupportsMonitoring { get; }

    public bool HasObsOutput => !string.IsNullOrWhiteSpace(ObsOutputName);

    public IReadOnlyList<ChannelAccountRoleViewModel> Roles { get; }

    public string BotSummaryText => DescribeRoleSummary(Roles[0], "Бот", emptyLabel: "не назначен").Text;

    public StatusSeverity BotSummarySeverity => DescribeRoleSummary(Roles[0], "Бот", emptyLabel: "не назначен").Severity;

    public string BroadcasterSummaryText => DescribeRoleSummary(Roles[1], "Стример", emptyLabel: "–").Text;

    public StatusSeverity BroadcasterSummarySeverity => DescribeRoleSummary(Roles[1], "Стример", emptyLabel: "–").Severity;

    public string MonitoringSummaryText => MonitoringEnabled ? "Фоновый мониторинг: вкл." : "Фоновый мониторинг: выкл.";

    public string AutomationSummary => string.Join(", ", new[]
    {
        DisplayName,
        IsActive ? "Активный" : null,
        IsPreselectedNext ? "Следующий" : null,
        RuntimeStatus.BroadcastText,
        RuntimeStatus.ChatText,
        BotSummaryText,
        BroadcasterSummaryText,
        SupportsMonitoring ? MonitoringSummaryText : null,
        HasObsOutput ? $"Выход OBS: {ObsOutputName.Trim()}" : null,
    }.Where(static part => !string.IsNullOrWhiteSpace(part)));

    internal bool IsNew { get; set; }

    private void NotifyRoleSummaries()
    {
        OnPropertyChanged(nameof(BotSummaryText));
        OnPropertyChanged(nameof(BotSummarySeverity));
        OnPropertyChanged(nameof(BroadcasterSummaryText));
        OnPropertyChanged(nameof(BroadcasterSummarySeverity));
        OnPropertyChanged(nameof(AutomationSummary));
    }

    private static (string Text, StatusSeverity Severity) DescribeRoleSummary(
        ChannelAccountRoleViewModel role, string label, string emptyLabel)
    {
        if (!role.CanManageAccount)
        {
            return (string.Empty, StatusSeverity.None);
        }

        if (string.IsNullOrWhiteSpace(role.AccountId))
        {
            return ($"{label}: {emptyLabel}", role.Role == PlatformAuthRole.Bot ? StatusSeverity.Warning : StatusSeverity.None);
        }

        var name = role.AccountDisplayName ?? role.AccountId;
        if (!role.NeedsVerification && role.StatusSeverity == StatusSeverity.Success)
        {
            return ($"{label}: {name} ✓", StatusSeverity.Success);
        }

        var severity = role.StatusSeverity == StatusSeverity.None && role.NeedsVerification
            ? StatusSeverity.Warning
            : role.StatusSeverity;
        return ($"{label}: {name}", severity);
    }

    internal void AcceptEdits()
    {
        IsNew = false;
        _savedDisplayName = DisplayName;
        _savedHandle = Handle;
        _savedMonitoring = MonitoringEnabled;
        _savedObsOutputName = ObsOutputName;
        foreach (var role in Roles)
        {
            if (role.IsEdited && !role.IsPendingVerification)
            {
                role.AcceptEdits();
            }
        }
    }

    internal void ApplyEditsTo(ChannelCatalogEntry current)
    {
        if (IsNew || DisplayName != _savedDisplayName)
        {
            current.DisplayName = DisplayName.Trim();
        }

        if (IsNew || Handle != _savedHandle)
        {
            current.Handle = Handle.Trim();
        }

        if (IsNew || MonitoringEnabled != _savedMonitoring)
        {
            current.MonitoringEnabled = MonitoringEnabled;
        }

        if (IsNew || ObsOutputName != _savedObsOutputName)
        {
            current.ObsOutputName = ObsOutputNames.NormalizeBinding(ObsOutputName);
        }

        foreach (var role in Roles.Where(role => (IsNew || role.IsEdited) && !role.IsPendingVerification))
        {
            role.ApplyTo(current);
        }
    }

    public ChannelCatalogEntry ToEntry()
    {
        var entry = new ChannelCatalogEntry
        {
            Platform = Platform,
            ChannelId = ChannelId,
            DisplayName = DisplayName.Trim(),
            Handle = Handle.Trim(),
            ChannelUrl = _channelUrl,
            KnownAliases = [.. _aliases],
            IsConfigured = true,
            MonitoringEnabled = MonitoringEnabled,
            ObsOutputName = ObsOutputNames.NormalizeBinding(ObsOutputName),
            Parameters = new(_parameters, StringComparer.Ordinal),
        };
        foreach (var role in Roles)
        {
            role.ApplyTo(entry);
        }
        return entry;
    }

    partial void OnDisplayNameChanged(string value) => _onTextEdited();
    partial void OnHandleChanged(string value) => _onTextEdited();
    partial void OnMonitoringEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(MonitoringSummaryText));
        OnPropertyChanged(nameof(AutomationSummary));
        _onEdited();
    }

    partial void OnObsOutputNameChanged(string value)
    {
        if (!_suppressTextDebounce)
        {
            _onTextEdited();
        }
    }

    [RelayCommand]
    private void ClearObsOutput()
    {
        _suppressTextDebounce = true;
        try
        {
            ObsOutputName = string.Empty;
        }
        finally
        {
            _suppressTextDebounce = false;
        }

        _onEdited();
    }

    [RelayCommand]
    private void CopyChannelId() => _copyChannelId?.Invoke(this);

    [RelayCommand]
    private Task MakeActiveAsync() => _setActive(this);

    [RelayCommand]
    private Task RemoveAsync() => _remove(this);

}

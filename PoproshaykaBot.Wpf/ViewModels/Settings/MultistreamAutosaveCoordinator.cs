using CommunityToolkit.Mvvm.ComponentModel;
using KeepShell.Services.Platform;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Settings;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using System.Collections.Specialized;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public enum MultistreamAutosaveSlice
{
    None = 0,
    TwitchAccess = 1,
    YouTubeAccess = 2,
    PlatformLifecycle = 3,
    ChannelGroups = 4,
    TwitchChat = 5,
}

public sealed record MultistreamAutosaveStatus(
    StatusSeverity Severity,
    string Text,
    bool IsSaving,
    bool HasValidationError,
    IReadOnlySet<MultistreamAutosaveSlice> InvalidSliceKeys)
{
    public static MultistreamAutosaveStatus Idle { get; } = new(
        StatusSeverity.None,
        string.Empty,
        IsSaving: false,
        HasValidationError: false,
        InvalidSliceKeys: new HashSet<MultistreamAutosaveSlice>());
}

public sealed class MultistreamAutosaveCoordinator : ObservableObject, IDisposable
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly SettingsPageViewModel _settingsPage;
    private readonly SettingsManager _settingsManager;
    private readonly KestrelHttpServer _kestrelHttpServer;
    private readonly IEventBus _eventBus;
    private readonly AccountsStore? _accountsStore;
    private readonly YouTubeSettingsStore? _youtubeSettingsStore;
    private readonly YouTubeAccountsStore? _youtubeAccountsStore;
    private readonly PlatformLifecycleSettingsStore? _platformLifecycleStore;
    private readonly ChannelCatalogStore? _catalogStore;
    private readonly ITargetChannelProvider? _targetChannelProvider;
    private readonly IUiDispatcher? _uiDispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MultistreamAutosaveCoordinator>? _logger;
    private readonly TimeSpan _debounceDelay;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private readonly HashSet<MultistreamAutosaveSlice> _pendingDebouncedSlices = [];
    private readonly HashSet<MultistreamAutosaveSlice> _invalidSlices = [];
    private readonly HashSet<MultistreamAutosaveSlice> _failedWriteSlices = [];
    private readonly Dictionary<MultistreamAutosaveSlice, string> _validationMessages = [];
    private readonly List<ChannelGroupDraftViewModel> _subscribedGroupDrafts = [];
    private readonly List<ChannelGroupMemberChoiceViewModel> _subscribedGroupMembers = [];
    private readonly List<PlatformLifecycleItemViewModel> _subscribedLifecycleItems = [];
    private List<string> _knownGroupIds = [];

    private OAuthSettingsViewModel? _oauth;
    private BasicSettingsSectionViewModel? _basic;
    private YouTubeSettingsSectionViewModel? _youTube;
    private BotLifecycleAutomationSectionViewModel? _botLifecycle;
    private ChannelGroupsSettingsSectionViewModel? _channelGroups;

    private IUiTimer? _debounceTimer;
    private CancellationTokenSource? _fallbackDebounceCts;
    private StreamingPlatform? _pendingLifecyclePlatform;
    private MultistreamAutosaveStatus _status = MultistreamAutosaveStatus.Idle;
    private bool _isSaving;
    private bool _suppressEvents;
    private bool _disposed;

    public MultistreamAutosaveCoordinator(
        SettingsPageViewModel settingsPage,
        AccountsStore? accountsStore = null,
        YouTubeSettingsStore? youtubeSettingsStore = null,
        YouTubeAccountsStore? youtubeAccountsStore = null,
        PlatformLifecycleSettingsStore? platformLifecycleStore = null,
        ChannelCatalogStore? catalogStore = null,
        ITargetChannelProvider? targetChannelProvider = null,
        IUiDispatcher? uiDispatcher = null,
        TimeProvider? timeProvider = null,
        ILogger<MultistreamAutosaveCoordinator>? logger = null,
        TimeSpan? debounceDelay = null)
    {
        ArgumentNullException.ThrowIfNull(settingsPage);

        var delay = debounceDelay ?? DefaultDebounceDelay;
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceDelay), delay, "Задержка автосохранения не может быть отрицательной.");
        }

        _settingsPage = settingsPage;
        _settingsManager = settingsPage.SettingsManager;
        _kestrelHttpServer = settingsPage.KestrelHttpServer;
        _eventBus = settingsPage.EventBus;
        _accountsStore = accountsStore;
        _youtubeSettingsStore = youtubeSettingsStore;
        _youtubeAccountsStore = youtubeAccountsStore;
        _platformLifecycleStore = platformLifecycleStore;
        _catalogStore = catalogStore;
        _targetChannelProvider = targetChannelProvider;
        _uiDispatcher = uiDispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _debounceDelay = delay;
    }

    public event EventHandler? StatusChanged;

    public event Action<StreamingPlatform?>? SliceSaved;

    public bool IsActive { get; private set; }

    public MultistreamAutosaveStatus Status
    {
        get => _status;
        private set
        {
            if (Equals(_status, value))
            {
                return;
            }

            _status = value;
            OnPropertyChanged();
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool HasPendingWork => _pendingDebouncedSlices.Count > 0 || _isSaving;

    public bool HasInvalidDrafts => _invalidSlices.Count > 0;

    public bool HasFailedWrites => _failedWriteSlices.Count > 0;

    public bool HasValidationError(StreamingPlatform platform) => platform switch
    {
        StreamingPlatform.Twitch => _invalidSlices.Contains(MultistreamAutosaveSlice.TwitchAccess),
        StreamingPlatform.YouTube => _invalidSlices.Contains(MultistreamAutosaveSlice.YouTubeAccess),
        _ => false,
    };

    public void Attach()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsActive)
        {
            return;
        }

        SubscribeSectionEvents();
        _settingsPage.DraftReloaded += OnSettingsDraftReloaded;

        if (_uiDispatcher is not null && _debounceTimer is null)
        {
            _debounceTimer = _uiDispatcher.CreateAsyncTimer(_debounceDelay, OnDebounceTimerTickAsync, OnBackgroundSaveFailure);
        }

        IsActive = true;
    }

    public void Detach()
    {
        if (!IsActive)
        {
            return;
        }

        IsActive = false;
        StopDebounceTimer();
        ClearPendingDebouncedSlices();
        _settingsPage.DraftReloaded -= OnSettingsDraftReloaded;
        UnsubscribeSectionEvents();
    }

    private void OnSettingsDraftReloaded(object? sender, EventArgs e)
    {
        if (_disposed || !IsActive)
        {
            return;
        }

        UnsubscribeSectionEvents();
        SubscribeSectionEvents();
    }

    private void SubscribeSectionEvents()
    {
        _oauth = _settingsPage.FindSectionContent<OAuthSettingsViewModel>();
        _basic = _settingsPage.FindSectionContent<BasicSettingsSectionViewModel>();
        _youTube = _settingsPage.FindSectionContent<YouTubeSettingsSectionViewModel>();
        _botLifecycle = _settingsPage.FindSectionContent<BotLifecycleAutomationSectionViewModel>();
        _channelGroups = _settingsPage.FindSectionContent<ChannelGroupsSettingsSectionViewModel>();

        if (_oauth is not null)
        {
            _oauth.PropertyChanged += OnOAuthPropertyChanged;
        }

        if (_basic is not null)
        {
            _basic.PropertyChanged += OnBasicPropertyChanged;
        }

        if (_youTube is not null)
        {
            _youTube.PropertyChanged += OnYouTubePropertyChanged;
        }

        if (_botLifecycle is not null)
        {
            _botLifecycle.Platforms.CollectionChanged += OnLifecyclePlatformsCollectionChanged;
            SubscribeLifecycleItems();
        }

        if (_channelGroups is not null)
        {
            _channelGroups.Edited += OnChannelGroupsEdited;
            _channelGroups.Groups.CollectionChanged += OnChannelGroupsCollectionChanged;
            ResubscribeChannelGroups();
        }
    }

    private void UnsubscribeSectionEvents()
    {
        if (_oauth is not null)
        {
            _oauth.PropertyChanged -= OnOAuthPropertyChanged;
        }

        if (_basic is not null)
        {
            _basic.PropertyChanged -= OnBasicPropertyChanged;
        }

        if (_youTube is not null)
        {
            _youTube.PropertyChanged -= OnYouTubePropertyChanged;
        }

        if (_botLifecycle is not null)
        {
            _botLifecycle.Platforms.CollectionChanged -= OnLifecyclePlatformsCollectionChanged;
            UnsubscribeLifecycleItems();
        }

        if (_channelGroups is not null)
        {
            _channelGroups.Edited -= OnChannelGroupsEdited;
            _channelGroups.Groups.CollectionChanged -= OnChannelGroupsCollectionChanged;
            UnsubscribeChannelGroups();
        }
    }

    public async Task<bool> FlushAsync()
    {
        if (_disposed)
        {
            return !HasInvalidDrafts;
        }

        StopDebounceTimer();

        await _saveGate.WaitAsync(CancellationToken.None);
        try
        {
            var retriedFailed = false;
            var allSucceeded = true;
            while (true)
            {
                StopDebounceTimer();
                var slices = TakePendingDebouncedSlices();
                if (!retriedFailed && _failedWriteSlices.Count > 0)
                {
                    retriedFailed = true;
                    foreach (var failed in _failedWriteSlices)
                    {
                        if (!slices.Contains(failed))
                        {
                            slices.Add(failed);
                        }
                    }
                }

                if (slices.Count == 0)
                {
                    break;
                }

                allSucceeded &= await SaveSlicesUnderGateAsync(slices, lifecyclePlatform: null);
            }

            return allSucceeded && !HasInvalidDrafts && !HasFailedWrites;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public void DiscardInvalidDrafts() => DiscardUnpersistedDrafts();

    public void DiscardUnpersistedDrafts()
    {
        if (_disposed)
        {
            return;
        }

        _suppressEvents = true;
        try
        {
            if (_invalidSlices.Contains(MultistreamAutosaveSlice.TwitchAccess)
                || _failedWriteSlices.Contains(MultistreamAutosaveSlice.TwitchAccess)
                || IsSliceInvalid(MultistreamAutosaveSlice.TwitchAccess))
            {
                _pendingDebouncedSlices.Remove(MultistreamAutosaveSlice.TwitchAccess);
                _oauth?.LoadApplication(_settingsManager.Current);
                _settingsPage.SyncSavedSliceBaseline(MultistreamAutosaveSlice.TwitchAccess, notifySaved: false);
                RemoveInvalidSlice(MultistreamAutosaveSlice.TwitchAccess);
                ClearFailedWrite(MultistreamAutosaveSlice.TwitchAccess);
            }

            if (_failedWriteSlices.Contains(MultistreamAutosaveSlice.TwitchChat))
            {
                _pendingDebouncedSlices.Remove(MultistreamAutosaveSlice.TwitchChat);
                _basic?.LoadSettings(_settingsManager.Current.Twitch);
                _settingsPage.SyncSavedSliceBaseline(MultistreamAutosaveSlice.TwitchChat, notifySaved: false);
                ClearFailedWrite(MultistreamAutosaveSlice.TwitchChat);
            }

            if (_invalidSlices.Contains(MultistreamAutosaveSlice.YouTubeAccess)
                || _failedWriteSlices.Contains(MultistreamAutosaveSlice.YouTubeAccess)
                || IsSliceInvalid(MultistreamAutosaveSlice.YouTubeAccess))
            {
                _pendingDebouncedSlices.Remove(MultistreamAutosaveSlice.YouTubeAccess);
                if (_youtubeSettingsStore is not null)
                {
                    var secret = _youtubeAccountsStore?.LoadClientSecret() ?? string.Empty;
                    _youTube?.Load(_youtubeSettingsStore.Load(), secret);
                }

                _settingsPage.SyncSavedSliceBaseline(MultistreamAutosaveSlice.YouTubeAccess, notifySaved: false);
                RemoveInvalidSlice(MultistreamAutosaveSlice.YouTubeAccess);
                ClearFailedWrite(MultistreamAutosaveSlice.YouTubeAccess);
            }

            if (_failedWriteSlices.Contains(MultistreamAutosaveSlice.PlatformLifecycle))
            {
                _pendingDebouncedSlices.Remove(MultistreamAutosaveSlice.PlatformLifecycle);
                _pendingLifecyclePlatform = null;
                if (_platformLifecycleStore is not null)
                {
                    _botLifecycle?.LoadSettings(_platformLifecycleStore.Load());
                }

                _settingsPage.SyncSavedSliceBaseline(MultistreamAutosaveSlice.PlatformLifecycle, notifySaved: false);
                ClearFailedWrite(MultistreamAutosaveSlice.PlatformLifecycle);
            }

            if (_invalidSlices.Contains(MultistreamAutosaveSlice.ChannelGroups)
                || _failedWriteSlices.Contains(MultistreamAutosaveSlice.ChannelGroups)
                || IsSliceInvalid(MultistreamAutosaveSlice.ChannelGroups))
            {
                _pendingDebouncedSlices.Remove(MultistreamAutosaveSlice.ChannelGroups);
                _channelGroups?.Load();
                ResubscribeChannelGroups();
                _settingsPage.SyncSavedSliceBaseline(MultistreamAutosaveSlice.ChannelGroups, notifySaved: false);
                RemoveInvalidSlice(MultistreamAutosaveSlice.ChannelGroups);
                ClearFailedWrite(MultistreamAutosaveSlice.ChannelGroups);
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        OnPropertyChanged(nameof(HasPendingWork));
        OnPropertyChanged(nameof(HasInvalidDrafts));
        OnPropertyChanged(nameof(HasFailedWrites));
        UpdateFinalStatus(savedAny: false, errorMessage: null);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Detach();
        _disposed = true;
        _saveGate.Dispose();
    }

    private void OnOAuthPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShouldIgnoreEvent())
        {
            return;
        }

        if (e.PropertyName is nameof(OAuthSettingsViewModel.ClientId)
            or nameof(OAuthSettingsViewModel.ClientSecret)
            or nameof(OAuthSettingsViewModel.RedirectUri))
        {
            ScheduleDebouncedSave(MultistreamAutosaveSlice.TwitchAccess);
        }
    }

    private void OnBasicPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShouldIgnoreEvent())
        {
            return;
        }

        if (e.PropertyName is nameof(BasicSettingsSectionViewModel.ChatDisplayAccount)
            or nameof(BasicSettingsSectionViewModel.FetchRecentMessages))
        {
            TriggerImmediateSave(MultistreamAutosaveSlice.TwitchChat);
        }
    }

    private void OnYouTubePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShouldIgnoreEvent())
        {
            return;
        }

        if (e.PropertyName == nameof(YouTubeSettingsSectionViewModel.Enabled))
        {
            TriggerImmediateSave(MultistreamAutosaveSlice.YouTubeAccess);
            return;
        }

        if (e.PropertyName is nameof(YouTubeSettingsSectionViewModel.ProjectId)
            or nameof(YouTubeSettingsSectionViewModel.ClientId)
            or nameof(YouTubeSettingsSectionViewModel.ClientSecret)
            or nameof(YouTubeSettingsSectionViewModel.DailyQuotaBudgetText))
        {
            ScheduleDebouncedSave(MultistreamAutosaveSlice.YouTubeAccess);
        }
    }

    private void OnLifecyclePlatformsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SubscribeLifecycleItems();
    }

    private void SubscribeLifecycleItems()
    {
        UnsubscribeLifecycleItems();
        if (_botLifecycle is null)
        {
            return;
        }

        foreach (var item in _botLifecycle.Platforms)
        {
            item.PropertyChanged += OnLifecycleItemPropertyChanged;
            _subscribedLifecycleItems.Add(item);
        }
    }

    private void UnsubscribeLifecycleItems()
    {
        foreach (var item in _subscribedLifecycleItems)
        {
            item.PropertyChanged -= OnLifecycleItemPropertyChanged;
        }

        _subscribedLifecycleItems.Clear();
    }

    private void OnLifecycleItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShouldIgnoreEvent() || sender is not PlatformLifecycleItemViewModel item)
        {
            return;
        }

        if (e.PropertyName is nameof(PlatformLifecycleItemViewModel.AutoConnectOnStreamOnline)
            or nameof(PlatformLifecycleItemViewModel.AutoDisconnectOnStreamOffline))
        {
            TriggerImmediateSave(MultistreamAutosaveSlice.PlatformLifecycle, item.Platform);
        }
    }

    private void OnChannelGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ResubscribeChannelGroups(updateKnownIds: _suppressEvents || _settingsPage.IsReloadingDraft);
    }

    private void ResubscribeChannelGroups(bool updateKnownIds = true)
    {
        UnsubscribeChannelGroups();
        if (_channelGroups is null)
        {
            return;
        }

        foreach (var group in _channelGroups.Groups)
        {
            group.PropertyChanged += OnGroupDraftPropertyChanged;
            _subscribedGroupDrafts.Add(group);

            foreach (var member in group.Channels)
            {
                member.PropertyChanged += OnGroupMemberPropertyChanged;
                _subscribedGroupMembers.Add(member);
            }
        }

        if (updateKnownIds)
        {
            _knownGroupIds = [.. _channelGroups.Groups.Select(static g => g.Id)];
        }
    }

    private void UnsubscribeChannelGroups()
    {
        foreach (var group in _subscribedGroupDrafts)
        {
            group.PropertyChanged -= OnGroupDraftPropertyChanged;
        }

        foreach (var member in _subscribedGroupMembers)
        {
            member.PropertyChanged -= OnGroupMemberPropertyChanged;
        }

        _subscribedGroupDrafts.Clear();
        _subscribedGroupMembers.Clear();
    }

    private void OnChannelGroupsEdited(object? sender, EventArgs e)
    {
        if (ShouldIgnoreEvent() || _channelGroups is null)
        {
            return;
        }

        var structureChanged = !GroupIdsMatch(_channelGroups.Groups);
        _knownGroupIds = [.. _channelGroups.Groups.Select(static g => g.Id)];

        if (structureChanged)
        {
            TriggerImmediateSave(MultistreamAutosaveSlice.ChannelGroups);
        }
        else
        {
            ScheduleDebouncedSave(MultistreamAutosaveSlice.ChannelGroups);
        }
    }

    private void OnGroupDraftPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShouldIgnoreEvent())
        {
            return;
        }

        if (e.PropertyName == nameof(ChannelGroupDraftViewModel.Name))
        {
            ScheduleDebouncedSave(MultistreamAutosaveSlice.ChannelGroups);
        }
    }

    private void OnGroupMemberPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ShouldIgnoreEvent())
        {
            return;
        }

        if (e.PropertyName == nameof(ChannelGroupMemberChoiceViewModel.IsSelected))
        {
            TriggerImmediateSave(MultistreamAutosaveSlice.ChannelGroups);
        }
    }

    private bool GroupIdsMatch(IReadOnlyList<ChannelGroupDraftViewModel> groups)
    {
        if (_knownGroupIds.Count != groups.Count)
        {
            return false;
        }

        for (var i = 0; i < groups.Count; i++)
        {
            if (!string.Equals(_knownGroupIds[i], groups[i].Id, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private bool ShouldIgnoreEvent() =>
        _disposed || !IsActive || _suppressEvents || _settingsPage.IsReloadingDraft;

    private void ScheduleDebouncedSave(MultistreamAutosaveSlice slice)
    {
        var added = _pendingDebouncedSlices.Add(slice);
        if (added)
        {
            OnPropertyChanged(nameof(HasPendingWork));
        }

        RestartDebounceTimer();
    }

    private void TriggerImmediateSave(MultistreamAutosaveSlice slice, StreamingPlatform? lifecyclePlatform = null)
    {
        var removed = _pendingDebouncedSlices.Remove(slice);
        if (_pendingDebouncedSlices.Count == 0)
        {
            StopDebounceTimer();
        }

        if (removed)
        {
            OnPropertyChanged(nameof(HasPendingWork));
        }

        if (slice == MultistreamAutosaveSlice.PlatformLifecycle && lifecyclePlatform.HasValue)
        {
            _pendingLifecyclePlatform = lifecyclePlatform;
        }

        _ = UiAsync.RunGuardedAsync(
            () => SaveImmediateSliceAsync(slice, lifecyclePlatform),
            OnBackgroundSaveFailure);
    }

    private void RestartDebounceTimer()
    {
        if (_debounceTimer is not null)
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
            return;
        }

        CancelFallbackDebounce();
        var cts = new CancellationTokenSource();
        _fallbackDebounceCts = cts;
        _ = UiAsync.RunGuardedAsync(
            () => RunFallbackDebounceAsync(cts.Token),
            OnBackgroundSaveFailure);
    }

    private void StopDebounceTimer()
    {
        _debounceTimer?.Stop();
        CancelFallbackDebounce();
    }

    private void CancelFallbackDebounce()
    {
        if (_fallbackDebounceCts is not null)
        {
            _fallbackDebounceCts.Cancel();
            _fallbackDebounceCts.Dispose();
            _fallbackDebounceCts = null;
        }
    }

    private async Task RunFallbackDebounceAsync(CancellationToken ct)
    {
        await Task.Delay(_debounceDelay, _timeProvider, ct);
        if (ct.IsCancellationRequested || _disposed || !IsActive)
        {
            return;
        }

        await FlushDebouncedTimerSlicesAsync();
    }

    private Task OnDebounceTimerTickAsync()
    {
        _debounceTimer?.Stop();
        return !_disposed && IsActive
            ? FlushDebouncedTimerSlicesAsync()
            : Task.CompletedTask;
    }

    private async Task FlushDebouncedTimerSlicesAsync()
    {
        await _saveGate.WaitAsync(CancellationToken.None);
        try
        {
            var slices = TakePendingDebouncedSlices();
            if (slices.Count == 0)
            {
                return;
            }

            await SaveSlicesUnderGateAsync(slices, lifecyclePlatform: null);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task SaveImmediateSliceAsync(MultistreamAutosaveSlice slice, StreamingPlatform? lifecyclePlatform)
    {
        if (_disposed)
        {
            return;
        }

        await _saveGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed)
            {
                return;
            }

            _pendingDebouncedSlices.Remove(slice);
            var effectiveLifecyclePlatform = slice == MultistreamAutosaveSlice.PlatformLifecycle
                ? lifecyclePlatform ?? _pendingLifecyclePlatform
                : null;
            _pendingLifecyclePlatform = null;

            await SaveSlicesUnderGateAsync([slice], effectiveLifecyclePlatform);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task<bool> SaveSlicesUnderGateAsync(
        IReadOnlyList<MultistreamAutosaveSlice> slices,
        StreamingPlatform? lifecyclePlatform)
    {
        SetIsSaving(true);
        Status = new(
            StatusSeverity.Info,
            "Сохранение...",
            IsSaving: true,
            HasValidationError: HasInvalidDrafts,
            InvalidSliceKeys: new HashSet<MultistreamAutosaveSlice>(_invalidSlices));

        var savedAny = false;
        var allSucceeded = true;
        string? errorMessage = null;

        try
        {
            foreach (var slice in slices)
            {
                if (_disposed)
                {
                    return false;
                }

                if (ValidateSlice(slice) is { } validationError)
                {
                    SetInvalidSlice(slice, validationError);
                    allSucceeded = false;
                    continue;
                }

                RemoveInvalidSlice(slice);

                bool saved;
                string? sliceError;
                StreamingPlatform? savedPlatform;
                try
                {
                    (saved, sliceError, savedPlatform) = await PersistSliceAsync(slice, lifecyclePlatform);
                }
                catch (Exception exception)
                {
                    _logger?.SettingsSaveFailed(exception);
                    saved = false;
                    sliceError = $"Не удалось сохранить настройки: {exception.Message}";
                    savedPlatform = null;
                }

                if (sliceError is not null)
                {
                    errorMessage = sliceError;
                    allSucceeded = false;
                }

                if (saved)
                {
                    savedAny = true;
                    ClearFailedWrite(slice);
                    _settingsPage.SyncSavedSliceBaseline(slice);
                    SliceSaved?.Invoke(savedPlatform);
                }
                else
                {
                    MarkFailedWrite(slice);
                    allSucceeded = false;
                }
            }
        }
        finally
        {
            SetIsSaving(false);
        }

        UpdateFinalStatus(savedAny, errorMessage);
        return allSucceeded && !HasInvalidDrafts && !HasFailedWrites;
    }

    private string? ValidateSlice(MultistreamAutosaveSlice slice) => slice switch
    {
        MultistreamAutosaveSlice.TwitchAccess when _oauth is not null
            && OAuthSettingsViewModel.ValidateRedirectUri(_oauth.RedirectUri, new(_oauth)) is { } result
            && result != ValidationResult.Success
            => result.ErrorMessage ?? "Укажите корректный Redirect URI – изменения не сохранены.",

        MultistreamAutosaveSlice.YouTubeAccess when _youTube is not null && _youTube.HasQuotaBudgetError
            => "В разделе «YouTube» указан некорректный бюджет квоты – изменения не сохранены.",

        MultistreamAutosaveSlice.ChannelGroups when _channelGroups is not null && _channelGroups.HasErrors
            => "Укажите название для каждой группы каналов – изменения не сохранены.",

        _ => null,
    };

    private bool IsSliceInvalid(MultistreamAutosaveSlice slice) => ValidateSlice(slice) is not null;

    private async Task<(bool Saved, string? ErrorMessage, StreamingPlatform? Platform)> PersistSliceAsync(
        MultistreamAutosaveSlice slice,
        StreamingPlatform? lifecyclePlatform)
    {
        return slice switch
        {
            MultistreamAutosaveSlice.TwitchAccess => await PersistTwitchAccessAsync(),
            MultistreamAutosaveSlice.TwitchChat => await PersistTwitchChatAsync(),
            MultistreamAutosaveSlice.YouTubeAccess => await PersistYouTubeAccessAsync(),
            MultistreamAutosaveSlice.PlatformLifecycle => PersistPlatformLifecycle(lifecyclePlatform),
            MultistreamAutosaveSlice.ChannelGroups => PersistChannelGroups(),
            _ => (false, null, null),
        };
    }

    private async Task<(bool Saved, string? ErrorMessage, StreamingPlatform? Platform)> PersistTwitchAccessAsync()
    {
        var currentTwitch = _settingsManager.Current.Twitch;
        var prevCredentials = new PlatformCredentialSnapshot(currentTwitch.ClientId, currentTwitch.ClientSecret);
        var prevPort = currentTwitch.HttpServerPort;

        AppSettings? savedSnapshot = null;
        var written = _settingsManager.Mutate(settings =>
        {
            _oauth?.SaveApplication(settings);
            ReconcileHttpServerPort(settings);
            savedSnapshot = JsonStoreClone.DeepClone(settings);
        });

        if (!written || savedSnapshot is null)
        {
            return (false, "Не удалось сохранить настройки Twitch на диск.", null);
        }

        if (_accountsStore is not null)
        {
            var currentCredentials = new PlatformCredentialSnapshot(
                savedSnapshot.Twitch.ClientId,
                savedSnapshot.Twitch.ClientSecret);
            var refreshes = prevCredentials.CollectAuthorizationRefreshes(
                StreamingPlatform.Twitch,
                currentCredentials,
                _accountsStore.ListContexts);
            foreach (var @event in refreshes)
            {
                await @event.PublishAsync(_eventBus);
            }
        }

        string? restartError = null;
        var newPort = savedSnapshot.Twitch.HttpServerPort;
        if (newPort != prevPort && _kestrelHttpServer.IsRunning)
        {
            try
            {
                _logger?.SettingsHttpServerRestarting(prevPort, newPort);
                await _kestrelHttpServer.StopAsync();
                await _kestrelHttpServer.StartAsync();
            }
            catch (Exception exception)
            {
                _logger?.SettingsHttpServerRestartFailed(exception, newPort);
                restartError = $"Настройки сохранены, но не удалось перезапустить HTTP-сервер на порту {newPort}.";
            }
        }

        return (true, restartError, StreamingPlatform.Twitch);
    }

    private async Task<(bool Saved, string? ErrorMessage, StreamingPlatform? Platform)> PersistTwitchChatAsync()
    {
        if (_basic is null)
        {
            return (false, null, null);
        }

        var currentTwitch = _settingsManager.Current.Twitch;
        var prevTargetChannel = _targetChannelProvider?.Current.Login ?? string.Empty;
        var prevChatDisplayAccount = currentTwitch.ChatDisplayAccount;

        AppSettings? savedSnapshot = null;
        var written = _settingsManager.Mutate(settings =>
        {
            settings.Twitch.ChatDisplayAccount = _basic.ChatDisplayAccount;
            settings.Twitch.FetchRecentMessages = _basic.FetchRecentMessages;
            savedSnapshot = JsonStoreClone.DeepClone(settings);
        });

        if (!written || savedSnapshot is null)
        {
            return (false, "Не удалось сохранить настройки чата Twitch на диск.", null);
        }

        if (prevChatDisplayAccount != savedSnapshot.Twitch.ChatDisplayAccount)
        {
            var targetChannel = _targetChannelProvider?.Current.Login ?? prevTargetChannel;
            await _eventBus.PublishAsync(
                new ChatDisplaySettingsChanged(targetChannel, savedSnapshot.Twitch.ChatDisplayAccount),
                CancellationToken.None);
        }

        return (true, null, null);
    }

    private async Task<(bool Saved, string? ErrorMessage, StreamingPlatform? Platform)> PersistYouTubeAccessAsync()
    {
        if (_youTube is null || _youtubeSettingsStore is null)
        {
            return (false, null, null);
        }

        var currentSettings = _youtubeSettingsStore.Load();
        var prevClientSecret = _youtubeAccountsStore?.LoadClientSecret() ?? string.Empty;
        var prevCredentials = new PlatformCredentialSnapshot(currentSettings.ClientId, prevClientSecret);

        var draft = JsonStoreClone.DeepClone(currentSettings);
        var preservedChannel = draft.Channel;
        _youTube.SaveApplication(draft, out var newClientSecret);
        draft.Channel = preservedChannel;

        var written = _youtubeSettingsStore.Save(draft);
        if (!written)
        {
            return (false, "Не удалось сохранить настройки YouTube на диск.", null);
        }

        if (_youtubeAccountsStore is not null
            && !string.Equals(prevClientSecret, newClientSecret, StringComparison.Ordinal))
        {
            bool secretWritten;
            try
            {
                secretWritten = _youtubeAccountsStore.SaveClientSecret(newClientSecret);
            }
            catch
            {
                TryRollbackYouTubeSettings(currentSettings);
                throw;
            }

            if (!secretWritten)
            {
                TryRollbackYouTubeSettings(currentSettings);
                return (false, "Не удалось сохранить настройки YouTube на диск.", null);
            }
        }

        if (_youtubeAccountsStore is not null)
        {
            var refreshes = prevCredentials.CollectAuthorizationRefreshes(
                StreamingPlatform.YouTube,
                new(draft.ClientId, newClientSecret),
                _youtubeAccountsStore.ListContexts);
            foreach (var @event in refreshes)
            {
                await @event.PublishAsync(_eventBus);
            }
        }

        return (true, null, StreamingPlatform.YouTube);
    }

    private void TryRollbackYouTubeSettings(YouTubeSettings previousSettings)
    {
        try
        {
            _youtubeSettingsStore?.Save(previousSettings);
        }
        catch (Exception exception)
        {
            _logger?.SettingsSaveFailed(exception);
        }
    }

    private (bool Saved, string? ErrorMessage, StreamingPlatform? Platform) PersistPlatformLifecycle(
        StreamingPlatform? changedPlatform)
    {
        if (_botLifecycle is null || _platformLifecycleStore is null)
        {
            return (false, null, null);
        }

        PlatformLifecycleSettingsFile? savedFile = null;
        var written = _platformLifecycleStore.Mutate(file =>
        {
            _botLifecycle.SaveSettings(file);
            savedFile = JsonStoreClone.DeepClone(file);
        });

        if (!written)
        {
            return (false, "Не удалось сохранить настройки автозапуска на диск.", null);
        }

        if (savedFile is not null
            && savedFile.Platforms.TryGetValue(StreamingPlatform.Twitch, out var twitchLifecycle))
        {
            var synced = _settingsManager.Mutate(settings =>
            {
                settings.Twitch.BotLifecycleAutomation.AutoConnectOnStreamOnline = twitchLifecycle.AutoConnectOnStreamOnline;
                settings.Twitch.BotLifecycleAutomation.AutoDisconnectOnStreamOffline = twitchLifecycle.AutoDisconnectOnStreamOffline;
            });
            if (!synced)
            {
                return (false, "Не удалось синхронизировать настройки автозапуска в settings.json.", null);
            }
        }

        return (true, null, changedPlatform);
    }

    private (bool Saved, string? ErrorMessage, StreamingPlatform? Platform) PersistChannelGroups()
    {
        if (_channelGroups is null || _catalogStore is null)
        {
            return (false, null, null);
        }

        var written = _catalogStore.Mutate(settings => _channelGroups.ApplyTo(settings));
        if (written && !_catalogStore.VerifyPersisted())
        {
            return (false, "Не удалось подтвердить запись групп каналов на диске.", null);
        }

        if (!written)
        {
            return (false, "Не удалось сохранить группы каналов на диск.", null);
        }

        return (true, null, null);
    }

    private void ReconcileHttpServerPort(AppSettings settings)
    {
        if (!RedirectUriPortResolver.TryResolve(settings.Twitch.RedirectUri, out var derivedPort))
        {
            _logger?.SettingsRedirectUriInvalid(settings.Twitch.RedirectUri);
            return;
        }

        if (settings.Twitch.HttpServerPort == derivedPort)
        {
            return;
        }

        _logger?.SettingsHttpPortUpdated(settings.Twitch.HttpServerPort, derivedPort);
        settings.Twitch.HttpServerPort = derivedPort;
    }

    private List<MultistreamAutosaveSlice> TakePendingDebouncedSlices()
    {
        if (_pendingDebouncedSlices.Count == 0)
        {
            return [];
        }

        var result = new List<MultistreamAutosaveSlice>(_pendingDebouncedSlices);
        _pendingDebouncedSlices.Clear();
        OnPropertyChanged(nameof(HasPendingWork));
        return result;
    }

    private void ClearPendingDebouncedSlices()
    {
        if (_pendingDebouncedSlices.Count == 0)
        {
            return;
        }

        _pendingDebouncedSlices.Clear();
        OnPropertyChanged(nameof(HasPendingWork));
    }

    private void SetIsSaving(bool value)
    {
        if (_isSaving == value)
        {
            return;
        }

        _isSaving = value;
        OnPropertyChanged(nameof(HasPendingWork));
    }

    private void SetInvalidSlice(MultistreamAutosaveSlice slice, string message)
    {
        var added = _invalidSlices.Add(slice);
        _validationMessages[slice] = message;
        if (added)
        {
            OnPropertyChanged(nameof(HasInvalidDrafts));
        }
    }

    private void RemoveInvalidSlice(MultistreamAutosaveSlice slice)
    {
        _validationMessages.Remove(slice);
        if (_invalidSlices.Remove(slice))
        {
            OnPropertyChanged(nameof(HasInvalidDrafts));
        }
    }

    private void MarkFailedWrite(MultistreamAutosaveSlice slice)
    {
        if (_failedWriteSlices.Add(slice))
        {
            OnPropertyChanged(nameof(HasFailedWrites));
        }
    }

    private void ClearFailedWrite(MultistreamAutosaveSlice slice)
    {
        if (_failedWriteSlices.Remove(slice))
        {
            OnPropertyChanged(nameof(HasFailedWrites));
        }
    }

    private void UpdateFinalStatus(bool savedAny, string? errorMessage)
    {
        if (_invalidSlices.Count > 0)
        {
            var warningText = _validationMessages.Values.FirstOrDefault()
                ?? "Исправьте ошибки ввода – изменения не сохранены.";
            Status = new(
                StatusSeverity.Warning,
                warningText,
                IsSaving: false,
                HasValidationError: true,
                InvalidSliceKeys: new HashSet<MultistreamAutosaveSlice>(_invalidSlices));
            return;
        }

        if (errorMessage is not null)
        {
            Status = new(
                StatusSeverity.Error,
                errorMessage,
                IsSaving: false,
                HasValidationError: false,
                InvalidSliceKeys: new HashSet<MultistreamAutosaveSlice>());
            return;
        }

        if (savedAny)
        {
            Status = new(
                StatusSeverity.Success,
                "Сохранено автоматически",
                IsSaving: false,
                HasValidationError: false,
                InvalidSliceKeys: new HashSet<MultistreamAutosaveSlice>());
            return;
        }

        Status = MultistreamAutosaveStatus.Idle;
    }

    private void OnBackgroundSaveFailure(Exception exception)
    {
        _logger?.SettingsSaveFailed(exception);
        Status = new(
            StatusSeverity.Error,
            $"Ошибка автосохранения: {exception.Message}",
            IsSaving: false,
            HasValidationError: HasInvalidDrafts,
            InvalidSliceKeys: new HashSet<MultistreamAutosaveSlice>(_invalidSlices));
    }
}

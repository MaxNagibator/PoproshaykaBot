using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.ViewModels;
using MahApps.Metro.IconPacks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Broadcast.Profiles;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Broadcasting;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Helix;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class BroadcastProfilesTileViewModel : DashboardTileViewModel, IDisposable
{
    public const string NotWrittenNotice = "Профили изменены до перезапуска. В файл изменения не записаны: туда только что перенесены данные предыдущей версии. Перезапустите приложение и повторите правку.";

    private readonly BroadcastProfilesManager _manager;
    private readonly BroadcastProfilesStore _profiles;
    private readonly IChatPlatformRegistry _platforms;
    private readonly IChannelInformationApplier _applier;
    private readonly ITwitchChannelsApi _channelsApi;
    private readonly IBroadcasterIdProvider _broadcasterId;
    private readonly IDialogService _dialogService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BroadcastProfilesTileViewModel>? _logger;
    private readonly List<IDisposable> _subs = [];

    private sealed record FailedPatchRetry(string? Title, string? GameId, string? GameName);

    private Guid? _activeProfileId;
    private Guid? _applyingProfileId;
    private FailedPatchRetry? _failedPatch;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfiles))]
    [NotifyPropertyChangedFor(nameof(GrowsWithSpace))]
    private ObservableCollection<BroadcastProfileItemViewModel> _items = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryLastApply))]
    [NotifyCanExecuteChangedFor(nameof(RetryLastApplyCommand))]
    private Guid? _lastFailedProfileId;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasStatusMessage;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private bool _isStatusWarning;

    [ObservableProperty]
    private string? _unsavedNotice;

    public bool HasProfiles => Items.Count > 0;

    public bool CanRetryLastApply =>
        !_applyingProfileId.HasValue
        && (_failedPatch is not null
            || (LastFailedProfileId.HasValue && Items.Any(item => item.Profile.Id == LastFailedProfileId.Value)));

    public override PackIconLucideKind Icon => PackIconLucideKind.ListChecks;

    public override string CompactTitle => "Профили";

    public override bool GrowsWithSpace => HasProfiles;

    public BroadcastProfilesTileViewModel(
        BroadcastProfilesManager manager,
        BroadcastProfilesStore profiles,
        IStreamStatus stream,
        IChannelInformationApplier applier,
        ITwitchChannelsApi channelsApi,
        IBroadcasterIdProvider broadcasterId,
        IDialogService dialogService,
        IServiceScopeFactory scopeFactory,
        IEventBus bus,
        IChatPlatformRegistry platforms,
        ILogger<BroadcastProfilesTileViewModel>? logger = null)
        : base("broadcast-profiles", "Профили эфира", maxWidth: 500, maxHeight: 320, minHeight: 144)
    {
        _manager = manager;
        _profiles = profiles;
        _platforms = platforms;
        _ = stream;
        _applier = applier;
        _channelsApi = channelsApi;
        _broadcasterId = broadcasterId;
        _dialogService = dialogService;
        _scopeFactory = scopeFactory;
        _logger = logger;

        HeaderActions.Add(new ToolbarItemViewModel(PackIconLucideKind.Plus, AddCommand, toolTip: "Добавить профиль"));
        HeaderActions.Add(new ToolbarItemViewModel(PackIconLucideKind.Pen, EditCurrentCommand, toolTip: "Из текущих настроек"));

        _subs.Add(bus.SubscribeOnUi<BroadcastProfilesChanged>(_ => ReloadItems()));
        _subs.Add(bus.SubscribeOnUi<BroadcastProfileApplying>(OnProfileApplying));
        _subs.Add(bus.SubscribeOnUi<BroadcastProfileApplied>(OnProfileApplied));
        _subs.Add(bus.SubscribeOnUi<BroadcastProfileApplyFailed>(OnProfileApplyFailed));
        _subs.Add(bus.SubscribeOnUi<ChannelInformationPatched>(_ =>
        {
            _failedPatch = null;
            LastFailedProfileId = null;
            ClearInFlightStates("✓ Применено", false);
        }));
        _subs.Add(bus.SubscribeOnUi<ChannelInformationPatchFailed>(e =>
        {
            LastFailedProfileId = null;
            _failedPatch = new(e.Title, e.GameId, e.GameName);
            ClearInFlightStates($"✗ {e.ErrorMessage}", true);
        }));
        _subs.Add(bus.SubscribeOnUi<StreamWentOnline>(_ => ReloadItems()));
        _subs.Add(bus.SubscribeOnUi<StreamWentOffline>(_ => ReloadItems()));
        _subs.Add(bus.SubscribeOnUi<StreamMetadataResolved>(_ => ReloadItems()));
        _subs.Add(bus.SubscribeOnUi<ChannelUpdated>(_ => ReloadItems()));
        _subs.Add(bus.SubscribeOnUi<ActiveChannelChanged>(_ => ReloadItems()));
        _subs.Add(bus.SubscribeOnUi<YouTubeActiveBroadcastChanged>(_ => ReloadItems()));

        _activeProfileId = profiles.Load().LastAppliedProfileId;
        ReloadItems();
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var profile = new BroadcastProfile { Name = $"Новый профиль {DateTime.Now:HH:mm:ss}" };

        if (await EditInDialogAsync(profile, null, null) is { } edited)
        {
            Persist(profile, edited.Platforms, edited.YouTubeMetadata);
        }
    }

    [RelayCommand]
    private async Task EditCurrentAsync()
    {
        ShowStatus("Загружаем текущие настройки…", false);

        BroadcastProfile draft;

        try
        {
            var broadcasterId = await _broadcasterId.GetAsync(CancellationToken.None);

            if (string.IsNullOrEmpty(broadcasterId))
            {
                ShowStatus("✗ Не удалось определить канал", true);
                return;
            }

            var info = await _channelsApi.GetChannelInformationAsync(broadcasterId, CancellationToken.None);

            if (info is null)
            {
                ShowStatus("✗ Не удалось загрузить настройки канала", true);
                return;
            }

            draft = new()
            {
                Id = Guid.Empty,
                Name = "(текущие настройки)",
                Title = info.Title,
                GameId = info.GameId,
                GameName = info.GameName,
                BroadcasterLanguage = string.IsNullOrEmpty(info.BroadcasterLanguage) ? "ru" : info.BroadcasterLanguage,
                Tags = info.Tags.ToList(),
            };

            ShowStatus(string.Empty, false);
        }
        catch (Exception ex)
        {
            _logger?.BroadcastProfileChannelFetchFailed(ex);
            ShowStatus($"✗ {HelixErrorMessages.SafeMessage(ex)}", true);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var dialog = scope.ServiceProvider.GetRequiredService<BroadcastProfileEditDialogViewModel>();
        dialog.LoadFrom(draft);
        dialog.ConfigureCurrentSettingsMode();

        if (!await _dialogService.ShowAsync(dialog))
        {
            return;
        }

        dialog.WriteTo(draft);

        var newProfileName = dialog.NewProfileName;

        if (string.IsNullOrEmpty(newProfileName))
        {
            ShowStatus("Применяется текущая конфигурация…", false);
            await ApplyGuardedAsync(async () => await _applier.ApplyAsync(draft, CancellationToken.None));
            return;
        }

        var saved = new BroadcastProfile
        {
            Name = newProfileName,
            Title = draft.Title,
            GameId = draft.GameId,
            GameName = draft.GameName,
            BroadcasterLanguage = draft.BroadcasterLanguage,
            Tags = draft.Tags.ToList(),
        };

        try
        {
            ReportWrite(_manager.Upsert(saved, dialog.GetSelectedPlatforms(), dialog.BuildYouTubeMetadata()));
        }
        catch (InvalidOperationException ex)
        {
            _logger?.BroadcastProfileSaveRejected(ex);
            ShowStatus(ex.Message, true);
            return;
        }

        ShowStatus($"Применяется «{saved.Name}»…", false);
        await ApplyGuardedAsync(async () => await _manager.ApplyAsync(saved.Id, CancellationToken.None));
    }

    private async Task EditProfileAsync(BroadcastProfileItemViewModel item)
    {
        var copy = CloneProfile(item.Profile);

        if (await EditInDialogAsync(copy, _manager.GetPlatforms(item.Profile.Id), _manager.GetYouTubeMetadata(item.Profile.Id)) is { } edited)
        {
            Persist(copy, edited.Platforms, edited.YouTubeMetadata);
        }
    }

    internal void OpenEditor(Guid profileId)
    {
        var item = Items.FirstOrDefault(candidate => candidate.Profile.Id == profileId);
        if (item?.EditCommand is { } edit && edit.CanExecute(null))
        {
            edit.Execute(null);
        }
    }

    private void DuplicateProfile(BroadcastProfileItemViewModel item)
    {
        var source = item.Profile;

        Persist(new()
        {
            Name = source.Name + " (копия)",
            Title = source.Title,
            GameId = source.GameId,
            GameName = source.GameName,
            BroadcasterLanguage = source.BroadcasterLanguage,
            Tags = source.Tags.ToList(),
        }, _manager.GetPlatforms(source.Id), _manager.GetYouTubeMetadata(source.Id));
    }

    private void DeleteProfile(BroadcastProfileItemViewModel item)
    {
        var profile = item.Profile;

        var confirmed = _dialogService.ConfirmWarning(
            "Удаление профиля",
            $"Удалить профиль «{profile.Name}»?");

        if (!confirmed)
        {
            return;
        }

        ReportWrite(_manager.Remove(profile.Id));
    }

    private async Task<(IReadOnlyCollection<StreamingPlatform> Platforms, BroadcastProfileYouTubeMetadata YouTubeMetadata)?> EditInDialogAsync(
        BroadcastProfile profile,
        IReadOnlySet<StreamingPlatform>? platforms,
        BroadcastProfileYouTubeMetadata? youtubeMetadata)
    {
        using var scope = _scopeFactory.CreateScope();
        var dialog = scope.ServiceProvider.GetRequiredService<BroadcastProfileEditDialogViewModel>();
        dialog.LoadFrom(profile, platforms, youtubeMetadata);

        if (!await _dialogService.ShowAsync(dialog))
        {
            return null;
        }

        dialog.WriteTo(profile);
        return (dialog.GetSelectedPlatforms(), dialog.BuildYouTubeMetadata());
    }

    private void Persist(
        BroadcastProfile profile,
        IReadOnlyCollection<StreamingPlatform> platforms,
        BroadcastProfileYouTubeMetadata? youtubeMetadata = null)
    {
        try
        {
            ReportWrite(_manager.Upsert(profile, platforms, youtubeMetadata));
        }
        catch (InvalidOperationException ex)
        {
            _logger?.BroadcastProfileSaveRejected(ex);
            ShowStatus(ex.Message, true);
        }
    }

    private void ReportWrite(bool written)
    {
        UnsavedNotice = written ? null : NotWrittenNotice;
    }

    private async Task ApplyGuardedAsync(Func<Task> apply)
    {
        try
        {
            await apply();
        }
        catch (Exception ex)
        {
            _logger?.BroadcastProfileApplyFailed(ex);
            ShowStatus($"✗ {HelixErrorMessages.SafeMessage(ex)}", true);
        }
    }

    private void ReloadItems()
    {
        var allProfiles = _manager.GetAll();
        var activeId = _activeProfileId ?? _profiles.Load().LastAppliedProfileId;

        if (activeId.HasValue && allProfiles.All(p => p.Id != activeId.Value))
        {
            _activeProfileId = null;
            activeId = null;
        }

        Items = new ObservableCollection<BroadcastProfileItemViewModel>(
            allProfiles.Select(p =>
            {
                var isActive = activeId.HasValue && p.Id == activeId.Value;
                var syncSummary = isActive ? _manager.EvaluateSync(p, _platforms) : BroadcastProfileSyncSummary.Empty;
                var hasDrift = isActive && syncSummary.State == BroadcastProfileSyncState.Drifted;
                return new BroadcastProfileItemViewModel(
                    p,
                    isActive,
                    hasDrift,
                    ApplyProfileAsync,
                    AdjustNumberAsync,
                    EditProfileAsync,
                    DuplicateProfile,
                    DeleteProfile,
                    _manager.GetPlatforms(p.Id)
                        .Order()
                        .Select(platform => new BroadcastProfileTarget(platform, _platforms.GetDisplayName(platform)))
                        .ToArray(),
                    _manager.GetYouTubeMetadata(p.Id),
                    syncSummary,
                    _platforms.GetDisplayName);
            }));

        if (_applyingProfileId.HasValue)
        {
            var applying = Items.FirstOrDefault(item => item.Profile.Id == _applyingProfileId.Value);

            if (applying is not null)
            {
                applying.IsApplyInFlight = true;
            }
        }

        RefreshHeaderStatus();
        OnPropertyChanged(nameof(CanRetryLastApply));
        RetryLastApplyCommand.NotifyCanExecuteChanged();
    }

    public static TileHeaderStatus? DescribeProfileStatus(IReadOnlyList<BroadcastProfileItemViewModel> items)
    {
        var applying = items.FirstOrDefault(item => item.IsApplyInFlight);

        if (applying is not null)
        {
            return new($"Применяю «{applying.Name}»…",
                $"Профиль «{applying.Name}» применяется к каналу",
                StatusSeverity.Info);
        }

        var active = items.FirstOrDefault(item => item.IsActive);

        if (active is null)
        {
            return null;
        }

        return active.SyncState switch
        {
            BroadcastProfileSyncState.Drifted when active.DriftDetails is not null =>
                new($"{active.Name} · расходится с эфиром",
                    $"Применён профиль «{active.Name}». {active.DriftDetails}",
                    StatusSeverity.Warning),
            BroadcastProfileSyncState.Drifted when active.DriftedPlatformNames.Count > 0 =>
                new($"{active.Name} · расходится: {string.Join(", ", active.DriftedPlatformNames)}",
                    $"Применён профиль «{active.Name}», расхождение на: {string.Join(", ", active.DriftedPlatformNames)}",
                    StatusSeverity.Warning),
            BroadcastProfileSyncState.Drifted =>
                new($"{active.Name} · расходится с каналом",
                    $"Применён профиль «{active.Name}», но название или категория на канале сейчас другие",
                    StatusSeverity.Warning),
            BroadcastProfileSyncState.Pending when active.PendingPlatformNames.Count > 0 =>
                new($"{active.Name} · ожидает данные: {string.Join(", ", active.PendingPlatformNames)}",
                    $"Применён профиль «{active.Name}», ожидаются данные эфира: {string.Join(", ", active.PendingPlatformNames)}",
                    StatusSeverity.None),
            BroadcastProfileSyncState.Pending =>
                new($"{active.Name} · ожидает данные",
                    $"Применён профиль «{active.Name}», ожидаются данные эфира",
                    StatusSeverity.None),
            _ =>
                new(active.Name,
                    $"Применён профиль «{active.Name}»",
                    StatusSeverity.Success),
        };
    }

    public string? DriftWarning => Items.Any(item => item.IsApplyInFlight)
        ? null
        : Items.FirstOrDefault(item => item.IsActive && item.HasDrift)?.DriftDetails;

    private void RefreshHeaderStatus()
    {
        HeaderStatus = DescribeProfileStatus(Items);
        OnPropertyChanged(nameof(DriftWarning));
    }

    [RelayCommand(CanExecute = nameof(CanRetryLastApply))]
    private async Task RetryLastApplyAsync()
    {
        if (_failedPatch is { } patch)
        {
            _failedPatch = null;
            NotifyRetryChanged();
            ShowStatus("Применяются метаданные…", false);
            try
            {
                await _applier.ApplyPatchAsync(patch.Title, patch.GameId, patch.GameName, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger?.BroadcastProfileApplyFailed(ex);
                _failedPatch = patch;
                NotifyRetryChanged();
                ShowStatus($"✗ {ex.Message}", true);
            }

            return;
        }

        if (!LastFailedProfileId.HasValue)
        {
            return;
        }

        var item = Items.FirstOrDefault(candidate => candidate.Profile.Id == LastFailedProfileId.Value);
        if (item is not null)
        {
            await ApplyProfileAsync(item);
        }
    }

    private async Task ApplyProfileAsync(BroadcastProfileItemViewModel item)
    {
        _failedPatch = null;
        LastFailedProfileId = null;
        ShowStatus($"Применяется «{item.Profile.Name}»…", false);
        try
        {
            await _manager.ApplyAsync(item.Profile.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.BroadcastProfileApplyFailed(ex);
            LastFailedProfileId = item.Profile.Id;
            SetApplyInFlight(item.Profile.Id, false);
            ShowStatus($"✗ {ex.Message}", true);
        }
    }

    private async Task AdjustNumberAsync(BroadcastProfileItemViewModel item, int delta)
    {
        var profile = item.Profile;
        var newNumber = profile.CurrentNumber + delta;
        if (newNumber < 1)
        {
            return;
        }

        var wasActive = item.IsActive;
        var copy = CloneProfile(profile);
        copy.CurrentNumber = newNumber;

        try
        {
            ReportWrite(_manager.Upsert(copy));
        }
        catch (InvalidOperationException ex)
        {
            _logger?.BroadcastProfileSaveRejected(ex);
            ShowStatus($"✗ {ex.Message}", true);
            return;
        }

        if (!wasActive)
        {
            return;
        }

        ShowStatus($"Применяется «{copy.Name}»…", false);

        try
        {
            await _manager.ApplyAsync(copy.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.BroadcastProfileNumberAdjustFailed(ex, copy.Name);
            ShowStatus($"✗ {ex.Message}", true);
        }
    }

    private void OnProfileApplying(BroadcastProfileApplying @event)
    {
        _failedPatch = null;
        LastFailedProfileId = null;
        SetApplyInFlight(@event.Profile.Id, true);
        ShowStatus($"Применяется «{@event.Profile.Name}»…", false);
    }

    private void OnProfileApplied(BroadcastProfileApplied @event)
    {
        _activeProfileId = @event.Profile.Id;
        _failedPatch = null;
        if (BroadcastProfileApplySummary.IsPartial(@event.PlatformResults))
        {
            LastFailedProfileId = @event.Profile.Id;
            var message = BroadcastProfileApplySummary.FormatPartialStatus(
                @event.Profile.Name,
                @event.PlatformResults!,
                _platforms.GetDisplayName);
            ClearInFlightStates(message, isError: false, isWarning: true);
        }
        else
        {
            LastFailedProfileId = null;
            ClearInFlightStates($"✓ Применён профиль «{@event.Profile.Name}»", isError: false, isWarning: false);
        }

        ReloadItems();
    }

    private void OnProfileApplyFailed(BroadcastProfileApplyFailed @event)
    {
        _failedPatch = null;
        LastFailedProfileId = @event.Profile.Id;
        ClearInFlightStates($"✗ {@event.ErrorMessage}", true);
    }

    private void SetApplyInFlight(Guid profileId, bool value)
    {
        if (value)
        {
            _applyingProfileId = profileId;
        }
        else if (_applyingProfileId == profileId)
        {
            _applyingProfileId = null;
        }

        foreach (var item in Items)
        {
            if (item.Profile.Id == profileId)
            {
                item.IsApplyInFlight = value;
                break;
            }
        }

        RefreshHeaderStatus();
        OnPropertyChanged(nameof(CanRetryLastApply));
        RetryLastApplyCommand.NotifyCanExecuteChanged();
    }

    private void ClearInFlightStates(string message, bool isError, bool isWarning = false)
    {
        _applyingProfileId = null;

        foreach (var item in Items)
        {
            item.IsApplyInFlight = false;
        }

        RefreshHeaderStatus();

        ShowStatus(message, isError, isWarning);
        NotifyRetryChanged();
    }

    private void NotifyRetryChanged()
    {
        OnPropertyChanged(nameof(CanRetryLastApply));
        RetryLastApplyCommand.NotifyCanExecuteChanged();
    }

    private void ShowStatus(string message, bool isError, bool isWarning = false)
    {
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusWarning = !isError && isWarning;
        HasStatusMessage = !string.IsNullOrEmpty(message);
    }

    private static BroadcastProfile CloneProfile(BroadcastProfile source)
    {
        return new()
        {
            Id = source.Id,
            Name = source.Name,
            Title = source.Title,
            GameId = source.GameId,
            GameName = source.GameName,
            BroadcasterLanguage = source.BroadcasterLanguage,
            Tags = source.Tags.ToList(),
            ObsSceneName = source.ObsSceneName,
            CurrentNumber = source.CurrentNumber,
            LastApplyAt = source.LastApplyAt,
            LastAutoAdvanceAt = source.LastAutoAdvanceAt,
        };
    }

    public void Dispose()
    {
        foreach (var sub in _subs)
        {
            sub.Dispose();
        }

        _subs.Clear();
    }
}

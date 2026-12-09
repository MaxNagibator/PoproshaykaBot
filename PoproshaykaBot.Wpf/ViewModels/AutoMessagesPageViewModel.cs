using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Broadcasting;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed record BotMessageOption(string Key, string Group, string Title);
public sealed record BroadcastProfileChoice(Guid? Id, string Name, bool IsMissing = false);

public sealed partial class AutoMessagesPageViewModel : ObservableObject, IUnsavedChangesPage, IDisposable
{
    private readonly Dictionary<string, BotMessageRule> _rules;
    private readonly SettingsManager _settings;
    private readonly IUnsavedChangesPrompt _prompt;
    private readonly IChatPlatformRegistry _platforms;
    private readonly IBroadcastPlatformTargetsProvider _targets;
    private readonly BroadcastProfilesStore _profiles;
    private readonly BroadcastScheduler _scheduler;
    private readonly IBroadcastState _broadcastState;
    private readonly IDialogService _dialogs;
    private readonly BotMessagingNavigation _navigation;
    private readonly IEventBus _events;
    private readonly ILogger<AutoMessagesPageViewModel> _logger;
    private readonly IDisposable[] _subscriptions;
    private BotMessageValues _saved = new(false, string.Empty);
    private BotMessageOption _activeOption;
    private bool _restoringSelection;
    private bool _loading;
    private Guid? _effectiveProfileId;
    private string _savedBroadcasts = string.Empty;

    [ObservableProperty]
    private BotMessageOption _selectedOption;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private string _template = string.Empty;

    [ObservableProperty]
    private string _interval = string.Empty;

    [ObservableProperty]
    private string? _notice;

    [ObservableProperty]
    private string _audienceText = string.Empty;

    [ObservableProperty]
    private string? _availabilityText;

    [ObservableProperty]
    private string _broadcastStatus = string.Empty;

    [ObservableProperty]
    private string? _lastDispatch;

    [ObservableProperty]
    private ScheduledBroadcastItemViewModel? _selectedBroadcast;

    public ObservableCollection<ScheduledBroadcastItemViewModel> Broadcasts { get; } = [];
    private IReadOnlyList<BroadcastProfileChoice> _profileChoices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleProfileChoices))]
    private string _profileSearch = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSchedule))]
    private bool _isEditingBroadcast;

    public bool ShowsSchedule => IsBroadcast && !IsEditingBroadcast;
    public bool SingleProfileScope => _profileChoices.Count == 1 && SelectedBroadcast?.BroadcastProfileId is null;
    public bool CanSearchProfiles => _profileChoices.Count > 4;

    public IReadOnlyList<BroadcastProfileChoice> VisibleProfileChoices
    {
        get
        {
            var selected = SelectedProfileChoice;
            if (string.IsNullOrWhiteSpace(ProfileSearch) && selected is not { IsMissing: true }) return _profileChoices;
            var choices = _profileChoices.Where(choice => choice.Id is null || choice == selected
                || choice.Name.Contains(ProfileSearch.Trim(), StringComparison.CurrentCultureIgnoreCase));
            // Сохраняем старое назначение, но не предлагаем удалённый профиль другим рассылкам.
            return selected is { IsMissing: true } ? [.. choices, selected] : [.. choices];
        }
    }

    public BroadcastProfileChoice? SelectedProfileChoice
    {
        get => SelectedBroadcast is not { } item ? null : _profileChoices.FirstOrDefault(choice => choice.Id == item.BroadcastProfileId)
            ?? new(item.BroadcastProfileId, "Профиль удалён", IsMissing: true);
        set
        {
            if (!_loading && value != null && SelectedBroadcast is { } item) item.BroadcastProfileId = value.Id;
        }
    }

    public AutoMessagesPageViewModel(
        SettingsManager settings, PollsStore polls, IUnsavedChangesPrompt prompt, IChatPlatformRegistry platforms,
        IBroadcastPlatformTargetsProvider targets, BroadcastProfilesStore profiles, BroadcastScheduler scheduler,
        BotMessagingNavigation navigation, IEventBus events, ILogger<AutoMessagesPageViewModel> logger,
        IBroadcastState broadcastState, IDialogService dialogs)
    {
        _settings = settings;
        _rules = BotMessageRule.Create(settings, polls).ToDictionary(rule => rule.Key, StringComparer.Ordinal);
        _prompt = prompt;
        _platforms = platforms;
        _targets = targets;
        _profiles = profiles;
        _scheduler = scheduler;
        _broadcastState = broadcastState;
        _dialogs = dialogs;
        _navigation = navigation;
        _events = events;
        _logger = logger;
        Options = [.. _rules.Values.Select(rule => new BotMessageOption(rule.Key, rule.Group, rule.Title))];
        _activeOption = _selectedOption = Options[0];

        _subscriptions =
        [
            events.SubscribeOnUi<PlatformConnectionChanged>(_ => RefreshRuntime()),
            events.SubscribeOnUi<BroadcastSchedulerStateChanged>(_ => RefreshRuntime()),
            events.SubscribeOnUi<BroadcastProfileApplied>(_ => RefreshRuntime()),
            events.SubscribeOnUi<BroadcastProfilesChanged>(_ =>
            {
                if (IsBroadcast) LoadBroadcastProfileChoices();
                RefreshRuntime();
            }),
        ];
        Load();
    }

    public IReadOnlyList<BotMessageOption> Options { get; }

    private BotMessageRule Rule => _rules[_activeOption.Key];

    public string Trigger => Rule.Trigger;
    public string ToggleLabel => Rule.ToggleLabel;
    public bool HasInterval => Rule.IntervalLabel is not null;
    public string IntervalLabel => Rule.IntervalLabel ?? string.Empty;
    public bool IsBroadcast => Rule.Audience == BotMessageAudience.ProfileTargets;
    public bool IsSingleMessage => !IsBroadcast;
    public bool IsFarewell => _activeOption.Key == "farewell";
    public bool CanRestoreDefaults => Rule.DefaultEnabled.HasValue;
    public string ApplyHint => IsBroadcast || HasInterval
        ? Rule.BlankHint : $"{Rule.BlankHint} Правка действует со следующего события.";
    public string? IntervalHint => _activeOption.Key switch
    {
        "poll-progress" => "От 15 до 3600 секунд. Изменение действует при следующем обновлении голосов.",
        _ => null,
    };
    public string? Placeholders
    {
        get
        {
            var examples = Rule.ExampleValues;
            return examples.Count > 0 ? string.Join(", ", examples.Keys.Select(key => $"{{{key}}}")) : null;
        }
    }
    public string Preview
    {
        get
        {
            var text = IsBroadcast ? SelectedBroadcast?.MessageTemplate ?? string.Empty
                : string.IsNullOrWhiteSpace(Template) && Template != _saved.Text
                ? Rule.DefaultForBlank ?? string.Empty
                : Template;
            var template = MessageTemplate.For(text);
            foreach (var (key, example) in Rule.ExampleValues)
            {
                template = template.With(key, example);
            }

            var result = template.Render();
            return string.IsNullOrWhiteSpace(result) ? "Публикация будет пропущена." : result;
        }
    }

    public bool HasUnsavedChanges => IsBroadcast
        ? Enabled != _saved.Enabled || SerializeBroadcasts() != _savedBroadcasts
        : Enabled != _saved.Enabled || Template != _saved.Text || Interval != FormatInterval(_saved.Interval);

    public string UnsavedChangesSubject => $"Изменены параметры «{_activeOption.Title}».";

    public void OnEnter()
    {
        if (HasUnsavedChanges)
        {
            RefreshRuntime();
            return;
        }

        Load();
    }

    public bool TryOpen(string key)
    {
        var option = Options.FirstOrDefault(item => item.Key == key);
        if (option is null)
        {
            return false;
        }

        SelectedOption = option;
        return ReferenceEquals(_activeOption, option);
    }

    partial void OnSelectedOptionChanged(BotMessageOption value)
    {
        if (_restoringSelection || ReferenceEquals(_activeOption, value))
        {
            return;
        }

        if (value is null || !ConfirmDraft("переходом к другому сообщению"))
        {
            _restoringSelection = true;
            SelectedOption = _activeOption;
            _restoringSelection = false;
            return;
        }

        _activeOption = value;
        Load();
    }

    private bool ConfirmDraft(string action)
    {
        return !HasUnsavedChanges || _prompt.Ask(UnsavedChangesSubject, action) switch
        {
            UnsavedChangesDecision.Save => SaveDraft(),
            UnsavedChangesDecision.Discard => true,
            _ => false,
        };
    }

    private void Load()
    {
        IsEditingBroadcast = false;
        _loading = true;
        _saved = Rule.Read();
        Enabled = _saved.Enabled;
        Template = _saved.Text;
        Interval = FormatInterval(_saved.Interval);
        if (IsBroadcast)
        {
            LoadBroadcasts();
            LoadBroadcastProfileChoices();
        }
        Notice = null;
        _loading = false;

        OnPropertyChanged(nameof(Trigger));
        OnPropertyChanged(nameof(ToggleLabel));
        OnPropertyChanged(nameof(ApplyHint));
        OnPropertyChanged(nameof(CanRestoreDefaults));
        OnPropertyChanged(nameof(IntervalLabel));
        OnPropertyChanged(nameof(IntervalHint));
        OnPropertyChanged(nameof(HasInterval));
        OnPropertyChanged(nameof(IsBroadcast));
        OnPropertyChanged(nameof(ShowsSchedule));
        OnPropertyChanged(nameof(IsSingleMessage));
        OnPropertyChanged(nameof(IsFarewell));
        OnPropertyChanged(nameof(Placeholders));
        OnPropertyChanged(nameof(Preview));
        RefreshRuntime();
        NotifyDraft();
    }

    private void RefreshRuntime()
    {
        var configured = _platforms.All.Where(platform => platform.IsConnected).Select(platform => platform.Id).ToHashSet();
        switch (Rule.Audience)
        {
            case BotMessageAudience.ProfileTargets:
                var profiles = _profiles.Load();
                var profile = profiles.Profiles.FirstOrDefault(item => item.Id == profiles.LastAppliedProfileId);
                if (_effectiveProfileId != profile?.Id)
                {
                    _effectiveProfileId = profile?.Id;
                    foreach (var item in Broadcasts) UpdateSummary(item);
                }
                var targets = _targets.GetTargetPlatforms();
                var source = profile is null ? "Профиль не применён" : $"Текущий профиль: «{profile.Name}»";
                AudienceText = $"{source}. Площадки: {FormatPlatforms(targets)}.";
                AvailabilityText = FormatUnavailable(targets.Where(platform => !configured.Contains(platform)));
                break;
            case BotMessageAudience.Twitch:
                AudienceText = "Только чат Twitch.";
                AvailabilityText = FormatUnavailable(configured.Contains(StreamingPlatform.Twitch) ? [] : [StreamingPlatform.Twitch]);
                break;
            default:
                AudienceText = Rule.Audience == BotMessageAudience.EventChat
                    ? "Чат площадки, на которой произошло событие."
                    : "Все подключённые чаты.";
                AvailabilityText = configured.Count == 0 ? "Сейчас нет подключённых чатов." : $"Подключены: {FormatPlatforms(configured)}.";
                break;
        }

        var selected = SelectedBroadcast;
        var next = selected == null ? null : _scheduler.GetNextBroadcastTime(selected.Id);
        var profileName = SelectedProfileChoice?.Name;
        BroadcastStatus = selected switch
        {
            null => "Рассылок нет.",
            { Enabled: false } => "Выбранная рассылка выключена.",
            _ when SelectedProfileChoice is { IsMissing: true } => "Профиль удалён. Выберите другой профиль в настройках рассылки.",
            { BroadcastProfileId: { } id } when id != _effectiveProfileId => $"Ожидание профиля «{profileName}».",
            _ when next is { } time => $"Следующая отправка «{selected.DisplayName}» в {time:HH:mm:ss}.",
            _ when _saved.Enabled => "Таймер остановлен. Автоматический режим включён.",
            _ => "Таймер остановлен. Запустить его можно на плитке «Рассылка».",
        };
        LastDispatch = selected is null ? null : BroadcastDeliveryText.Format(_scheduler.GetLastDispatch(selected.Id), _platforms);
        SendNowCommand.NotifyCanExecuteChanged();
    }

    private string FormatPlatforms(IEnumerable<StreamingPlatform> ids)
    {
        var names = ids.Order().Select(id => PlatformVisuals.GetDisplayName(id, _platforms));
        return string.Join(", ", names) is { Length: > 0 } result ? result : "нет";
    }

    private string? FormatUnavailable(IEnumerable<StreamingPlatform> ids)
    {
        var unavailable = ids.ToArray();
        return unavailable.Length > 0 ? $"Чат недоступен: {FormatPlatforms(unavailable)}." : null;
    }

    private static string FormatInterval(int? interval) => interval?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    partial void OnEnabledChanged(bool value) => NotifyDraft();
    partial void OnTemplateChanged(string value)
    {
        OnPropertyChanged(nameof(Preview));
        NotifyDraft();
    }
    partial void OnIntervalChanged(string value) => NotifyDraft();

    partial void OnSelectedBroadcastChanged(ScheduledBroadcastItemViewModel? value)
    {
        ProfileSearch = string.Empty;
        OnPropertyChanged(nameof(VisibleProfileChoices));
        OnPropertyChanged(nameof(SingleProfileScope));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(SelectedProfileChoice));
        if (!_loading) RefreshRuntime();
        EditBroadcastCommand.NotifyCanExecuteChanged();
        RemoveBroadcastCommand.NotifyCanExecuteChanged();
        SendNowCommand.NotifyCanExecuteChanged();
    }

    private void NotifyDraft()
    {
        if (_loading)
        {
            return;
        }

        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
        SendNowCommand.NotifyCanExecuteChanged();
    }

    private bool CanSave() => HasUnsavedChanges;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save() => SaveDraft();

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Revert() => Load();

    [RelayCommand]
    private void RestoreDefaults()
    {
        if (Rule.DefaultEnabled is { } enabled && Rule.DefaultForBlank is { } text)
        {
            Enabled = enabled;
            Template = text;
        }
    }

    private bool SaveDraft()
    {
        if (!HasUnsavedChanges)
        {
            return true;
        }

        if (Rule.Save is not { } save)
        {
            return SaveBroadcastDraft();
        }

        int? interval = null;
        if (HasInterval)
        {
            if (!int.TryParse(Interval, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                || value < Rule.MinimumInterval || value > Rule.MaximumInterval)
            {
                Notice = Rule.MaximumInterval == int.MaxValue
                    ? "Введите целое число от 1."
                    : $"Введите целое число от {Rule.MinimumInterval} до {Rule.MaximumInterval}.";
                return false;
            }

            interval = value;
        }

        try
        {
            if (!save(_saved, new(Enabled, Template, interval)))
            {
                Notice = "Файл настроек обновляется извне. Изменения не применились. После импорта перезапустите приложение.";
                return false;
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось сохранить правило публикации {RuleKey}", Rule.Key);
            Notice = "Изменения не сохранились. Проверьте доступ к файлу настроек и повторите.";
            return false;
        }

        Load();
        Notice = "Сохранено.";
        return true;
    }

    private void ApplySchedule(bool enablingAutomaticBroadcast)
    {
        if (enablingAutomaticBroadcast && !_broadcastState.IsAnyLive)
        {
            _scheduler.Stop();
        }
        else if (_scheduler.IsActive)
        {
            _scheduler.RefreshSchedule();
        }
        else if (enablingAutomaticBroadcast && _broadcastState.IsAnyLive && BroadcastChannelSelection.Resolve(_broadcastState, _platforms) is { } channel)
        {
            _scheduler.Start(channel);
        }
    }

    private bool CanSendNow() => IsBroadcast && SelectedBroadcast is { } selected && !HasUnsavedChanges && _scheduler.CanSend(selected.Id);

    [RelayCommand(CanExecute = nameof(CanSendNow))]
    private Task SendNowAsync() => SelectedBroadcast is { } item
        ? _scheduler.ManualSendAsync(item.Id)
        : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void EditBroadcast() => IsEditingBroadcast = true;

    [RelayCommand]
    private void ShowSchedule() => IsEditingBroadcast = false;

    [RelayCommand]
    private void AddBroadcast()
    {
        var item = new ScheduledBroadcastItemViewModel(new()
        {
            Name = $"Рассылка {Broadcasts.Count + 1}",
            Enabled = true,
            IntervalMinutes = 15,
            MessageTemplate = string.Empty,
            ShowInOverlay = false,
        });
        AttachBroadcast(item);
        Broadcasts.Add(item);
        SelectedBroadcast = item;
        IsEditingBroadcast = true;
        NotifyDraft();
    }

    private bool HasSelection() => SelectedBroadcast is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void RemoveBroadcast()
    {
        if (SelectedBroadcast is not { } item)
        {
            return;
        }

        IsEditingBroadcast = false;
        var index = Broadcasts.IndexOf(item);
        item.PropertyChanged -= OnBroadcastChanged;
        Broadcasts.Remove(item);
        SelectedBroadcast = Broadcasts.Count == 0 ? null : Broadcasts[Math.Min(index, Broadcasts.Count - 1)];
        NotifyDraft();
    }

    private void LoadBroadcasts()
    {
        var selectedId = SelectedBroadcast?.Id;
        foreach (var item in Broadcasts)
        {
            item.PropertyChanged -= OnBroadcastChanged;
        }
        Broadcasts.Clear();

        foreach (var source in _settings.Current.Twitch.AutoBroadcast.Broadcasts)
        {
            var item = new ScheduledBroadcastItemViewModel(source);
            AttachBroadcast(item);
            Broadcasts.Add(item);
        }

        SelectedBroadcast = Broadcasts.FirstOrDefault(item => item.Id == selectedId) ?? Broadcasts.FirstOrDefault();
        _savedBroadcasts = SerializeBroadcasts();
    }

    private void LoadBroadcastProfileChoices()
    {
        var choices = new List<BroadcastProfileChoice> { new(null, "Все профили") };
        foreach (var profile in _profiles.Load().Profiles.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            choices.Add(new(profile.Id, profile.Name));
        }

        _profileChoices = choices;
        if (!CanSearchProfiles) ProfileSearch = string.Empty;
        OnPropertyChanged(nameof(CanSearchProfiles));
        OnPropertyChanged(nameof(VisibleProfileChoices));
        OnPropertyChanged(nameof(SingleProfileScope));
        OnPropertyChanged(nameof(SelectedProfileChoice));
        foreach (var item in Broadcasts) UpdateSummary(item);
    }

    private void AttachBroadcast(ScheduledBroadcastItemViewModel item)
    {
        UpdateSummary(item);
        item.PropertyChanged += OnBroadcastChanged;
    }

    private void UpdateSummary(ScheduledBroadcastItemViewModel item)
    {
        var profile = _profileChoices.FirstOrDefault(choice => choice.Id == item.BroadcastProfileId);
        item.UpdateSummary(profile?.Name ?? "Профиль удалён", _effectiveProfileId);
    }

    private void OnBroadcastChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ScheduledBroadcastItemViewModel.ScheduleSummary) or nameof(ScheduledBroadcastItemViewModel.StateLabel) or nameof(ScheduledBroadcastItemViewModel.ScopeLabel) or nameof(ScheduledBroadcastItemViewModel.DisplayName)) return;
        if (sender is ScheduledBroadcastItemViewModel item && e.PropertyName is nameof(item.Interval) or nameof(item.Enabled) or nameof(item.BroadcastProfileId))
            UpdateSummary(item);
        if (e.PropertyName == nameof(ScheduledBroadcastItemViewModel.BroadcastProfileId))
        {
            OnPropertyChanged(nameof(VisibleProfileChoices));
            OnPropertyChanged(nameof(SingleProfileScope));
            OnPropertyChanged(nameof(SelectedProfileChoice));
        }
        if (e.PropertyName == nameof(ScheduledBroadcastItemViewModel.MessageTemplate)) OnPropertyChanged(nameof(Preview));
        if (!_loading && e.PropertyName is nameof(ScheduledBroadcastItemViewModel.Enabled) or nameof(ScheduledBroadcastItemViewModel.BroadcastProfileId)) RefreshRuntime();
        NotifyDraft();
    }

    private string SerializeBroadcasts() => string.Join('\n', Broadcasts.Select(item =>
        $"{item.Id:N}|{item.Name}|{item.Enabled}|{item.Interval}|{item.ShowInOverlay}|{item.BroadcastProfileId}|{item.MessageTemplate}"));

    private bool SaveBroadcastDraft()
    {
        var values = new List<ScheduledBroadcastMessage>(Broadcasts.Count);
        foreach (var item in Broadcasts)
        {
            if (!int.TryParse(item.Interval, NumberStyles.Integer, CultureInfo.InvariantCulture, out var interval)
                || interval < 1 || interval > BroadcastScheduler.MaximumIntervalMinutes)
            {
                SelectedBroadcast = item;
                IsEditingBroadcast = true;
                Notice = $"Для «{item.DisplayName}» укажите целый интервал от 1 до {BroadcastScheduler.MaximumIntervalMinutes} минут.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(item.MessageTemplate))
            {
                SelectedBroadcast = item;
                IsEditingBroadcast = true;
                Notice = $"У рассылки «{item.DisplayName}» пустой текст.";
                return false;
            }
            values.Add(item.ToSettings(interval));
        }

        var enablingAutomaticBroadcast = Enabled && !_saved.Enabled;
        if (enablingAutomaticBroadcast && _scheduler.IsActive && !_broadcastState.IsAnyLive
            && !_dialogs.Confirm("Переключение режима", "При включении автоматического режима рассылка остановится до начала эфира. Продолжить?"))
        {
            return false;
        }

        try
        {
            if (!_settings.Mutate(settings =>
                {
                    settings.Twitch.AutoBroadcast.AutoBroadcastEnabled = Enabled;
                    settings.Twitch.AutoBroadcast.Broadcasts = values;
                }))
            {
                Notice = "Файл настроек обновляется извне. Изменения не применились.";
                return false;
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось сохранить список периодических рассылок");
            Notice = "Изменения не сохранились. Проверьте доступ к файлу настроек и повторите.";
            return false;
        }

        ApplySchedule(enablingAutomaticBroadcast);
        Load();
        Notice = "Сохранено.";
        _ = _events.PublishAsync(new BroadcastScheduleSettingsChanged());
        return true;
    }

    [RelayCommand]
    private void OpenProfileTargets() => _navigation.OpenProfileTargets(SelectedBroadcast?.BroadcastProfileId ?? _effectiveProfileId);

    [RelayCommand]
    private void OpenFarewellCommand() => _navigation.OpenCommand("пока");

    public Task<bool> TrySaveUnsavedChangesAsync() => Task.FromResult(SaveDraft());

    internal bool TrySaveDraft() => SaveDraft();

    public void DiscardUnsavedChanges() => Load();

    public void Dispose()
    {
        foreach (var item in Broadcasts)
        {
            item.PropertyChanged -= OnBroadcastChanged;
        }
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }
}

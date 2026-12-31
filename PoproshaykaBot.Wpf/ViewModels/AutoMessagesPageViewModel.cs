using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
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
public sealed class BroadcastProfileChip(Guid? id, string name, Action<BroadcastProfileChip> toggle) : ObservableObject
{
    public Guid? Id { get; } = id;
    public string Name { get; } = name;
    public bool IsSelected
    {
        get => _selection;
        set { if (SetProperty(ref _selection, value)) toggle(this); }
    }

    internal void Select(bool selected) => SetProperty(ref _selection, selected, nameof(IsSelected));

    private bool _selection;

}

public sealed partial class AutoMessagesPageViewModel : ObservableObject, IUnsavedChangesPage, IDisposable
{
    private readonly Dictionary<string, BotMessageRule> _rules;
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
    private bool _changingRule;
    private bool _loading;
    private Guid? _effectiveProfileId;
    private string _savedBroadcasts = string.Empty;
    [ObservableProperty] private bool _showRuleEditor;
    public AutomaticMessageRulesViewModel? RuleEditor { get; }
    public bool IsLegacyOnly => RuleEditor is null;

    public BotMessageOption SelectedOption
    {
        get => _activeOption;
        set => SelectRule(value);
    }

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private string _template = string.Empty;

    [ObservableProperty]
    private string _interval = string.Empty;

    [ObservableProperty]
    private string? _notice;

    [ObservableProperty]
    private OverlayImageChoice? _image;

    partial void OnImageChanged(OverlayImageChoice? value) => NotifyDraft();

    [ObservableProperty]
    private string _audienceText = string.Empty;

    [ObservableProperty]
    private string? _availabilityText;

    [ObservableProperty]
    private string? _lastDispatch;

    [ObservableProperty]
    private ScheduledBroadcastItemViewModel? _selectedBroadcast;

    public ObservableCollection<ScheduledBroadcastItemViewModel> Broadcasts { get; } = [];
    private Dictionary<Guid, string> _profileNames = [];

    [ObservableProperty]
    private IReadOnlyList<BroadcastProfileChip> _profileChips = [];

    public string TimerLabel => _scheduler.IsActive ? "Идёт отправка по расписанию" : "Отправка по расписанию остановлена";
    public bool CanManageManualSchedule => IsBroadcast && !_scheduler.IsActive && !_scheduler.AutomaticStartEnabled;
    public string? NextScheduledSend => IsBroadcast && SelectedBroadcast is { } item && !HasUnsavedChanges
        && _scheduler.GetNextBroadcastTime(item.Id) is { } time ? $"Следующая отправка в {time:HH:mm:ss}." : null;

    public string? SendHint
    {
        get
        {
            if (!IsBroadcast || SelectedBroadcast is not { } item) return null;
            if (HasUnsavedChanges) return "Сначала сохраните изменения расписания.";
            if (_scheduler.CanSend(item.Id)) return null;
            if (string.IsNullOrWhiteSpace(item.MessageTemplate)) return "Введите текст сообщения.";
            if (!item.Enabled) return "Включите это сообщение в расписание.";
            if (!MatchesActiveProfile(item)) return item.BroadcastProfileIds.Any(_profileNames.ContainsKey)
                ? "Примените один из выбранных профилей эфира." : "Выберите существующий профиль рассылки.";
            if (!_scheduler.IsActive) return _saved.Enabled ? "Дождитесь запуска рассылки с началом эфира."
                : "Сначала запустите отправку по расписанию.";
            return "Сообщения нет в действующем расписании.";
        }
    }
    public string ConditionHint
    {
        get
        {
            if (SelectedBroadcast is not { } item || item.BroadcastProfileIds.Length == 0)
                return "Без ограничения, в том числе когда профиль не выбран.";
            if (item.BroadcastProfileIds.All(id => !_profileNames.ContainsKey(id)))
                return "Выбранные профили удалены. Рассылка не публикуется.";
            if (_effectiveProfileId is { } active && _profileNames.TryGetValue(active, out var name))
                return item.BroadcastProfileIds.Contains(active) ? $"Текущий профиль «{name}» выбран."
                    : $"Сейчас активен профиль «{name}» – это сообщение будет пропущено.";
            return "Сейчас профиль не применён – это сообщение будет пропущено.";
        }
    }

    private void ToggleProfile(BroadcastProfileChip chip)
    {
        if (SelectedBroadcast is not { } item) return;
        if (chip.Id is { } id)
        {
            item.BroadcastProfileIds = item.BroadcastProfileIds.Contains(id)
                ? [.. item.BroadcastProfileIds.Where(existing => existing != id)]
                : [.. item.BroadcastProfileIds.Append(id).Order()];
        }
        else if (item.BroadcastProfileIds.Length != 0) item.BroadcastProfileIds = [];
        else chip.Select(true);
    }

    public AutoMessagesPageViewModel(
        SettingsManager settings, PollsStore polls, IUnsavedChangesPrompt prompt, IChatPlatformRegistry platforms,
        IBroadcastPlatformTargetsProvider targets, BroadcastProfilesStore profiles, BroadcastScheduler scheduler,
        BotMessagingNavigation navigation, IEventBus events, ILogger<AutoMessagesPageViewModel> logger,
        IBroadcastState broadcastState, IDialogService dialogs, AutomaticMessageRulesViewModel? ruleEditor = null)
    {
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
        RuleEditor = ruleEditor;
        ShowRuleEditor = ruleEditor is not null;
        if (ruleEditor is not null)
        {
            ruleEditor.PropertyChanged += OnRuleEditorChanged;
            ruleEditor.Refresh();
        }
        Options = [.. _rules.Values.Select(rule => new BotMessageOption(rule.Key, rule.Group, rule.Title))];
        OtherOptions = [.. Options.Where(option => option.Key != "broadcast")];
        _activeOption = Options[0];

        _subscriptions =
        [
            events.SubscribeOnUi<PlatformConnectionChanged>(_ => RefreshRuntime()),
            events.SubscribeOnUi<BroadcastSchedulerStateChanged>(_ => RefreshRuntime()),
            events.SubscribeOnUi<BroadcastProfileApplied>(_ => RefreshRuntime()),
            events.SubscribeOnUi<BroadcastProfilesChanged>(_ =>
            {
                LoadBroadcastProfileChoices();
                RefreshRuntime();
            }),
        ];
        Load();
    }

    public IReadOnlyList<BotMessageOption> Options { get; }

    public IReadOnlyList<BotMessageOption> OtherOptions { get; }
    public BotMessageOption? SelectedOtherOption
    {
        get => IsBroadcast ? null : SelectedOption;
        set { if (value is not null) SelectedOption = value; }
    }

    public ScheduledBroadcastItemViewModel? ListedBroadcast => IsBroadcast ? SelectedBroadcast : null;

    public bool TrySelectBroadcast(ScheduledBroadcastItemViewModel row)
    {
        if (_loading || _changingRule || !Broadcasts.Contains(row)) return false;
        if (!IsBroadcast) return SelectRule(Options.Single(option => option.Key == "broadcast"), row);
        SelectedBroadcast = row;
        return true;
    }

    [RelayCommand]
    private void OpenSchedule() => TryOpen("broadcast");

    [RelayCommand]
    private void OpenRules()
    {
        if (RuleEditor is null || !ConfirmDraft("переходом к списку правил")) return;
        ShowRuleEditor = true;
        RuleEditor.Refresh();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void OnRuleEditorChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AutomaticMessageRulesViewModel.HasUnsavedChanges))
            OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private BotMessageRule Rule => _rules[_activeOption.Key];

    public string Trigger => Rule.Trigger;
    public string ToggleLabel => Rule.ToggleLabel;
    public bool HasInterval => Rule.IntervalLabel is not null;
    public string IntervalLabel => Rule.IntervalLabel ?? string.Empty;
    public bool IsBroadcast => Rule.Audience == BotMessageAudience.ProfileTargets;
    public string SaveLabel => IsBroadcast ? "Сохранить расписание" : "Сохранить";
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

    public bool HasUnsavedChanges => ShowRuleEditor && RuleEditor is not null ? RuleEditor.HasUnsavedChanges : IsBroadcast
        ? Enabled != _saved.Enabled || SerializeBroadcasts() != _savedBroadcasts
        : Enabled != _saved.Enabled || Template != _saved.Text || Image?.Id != _saved.ImageId || Image?.IsPending == true || Interval != FormatInterval(_saved.Interval);

    public string UnsavedChangesSubject => ShowRuleEditor && RuleEditor is not null
        ? RuleEditor.UnsavedChangesSubject : $"Изменены параметры «{_activeOption.Title}».";

    public void OnEnter()
    {
        if (ShowRuleEditor && RuleEditor is not null)
        {
            RuleEditor.Refresh();
            return;
        }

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

        if (RuleEditor is { } editor)
        {
            if (string.Equals(key, "broadcast", StringComparison.Ordinal))
            {
                if (ShowRuleEditor && !editor.ConfirmDraft()) return false;
                if (ShowRuleEditor)
                {
                    editor.Discard();
                    ShowRuleEditor = false;
                    Load();
                }
            }
            else if (TriggerForKey(key) is { } trigger)
            {
                if (!ShowRuleEditor && !ConfirmDraft("переходом к списку правил")) return false;
                ShowRuleEditor = true;
                editor.Open(trigger);
                return true;
            }
        }

        return SelectRule(option);
    }

    internal static AutomaticMessageTrigger? TriggerForKey(string key) => key switch
    {
        BotMessageKeys.Welcome => AutomaticMessageTrigger.FirstViewerMessage,
        BotMessageKeys.Farewell => AutomaticMessageTrigger.ViewerFarewell,
        BotMessageKeys.Connect => AutomaticMessageTrigger.BotConnected,
        BotMessageKeys.Disconnect => AutomaticMessageTrigger.BotDisconnecting,
        BotMessageKeys.StreamStart => AutomaticMessageTrigger.StreamStarted,
        BotMessageKeys.StreamStop => AutomaticMessageTrigger.StreamEnded,
        BotMessageKeys.StreamStats => AutomaticMessageTrigger.StreamStatisticsReady,
        BotMessageKeys.Punishment => AutomaticMessageTrigger.PointsRemoved,
        BotMessageKeys.Reward => AutomaticMessageTrigger.PointsAdded,
        BotMessageKeys.PollStart => AutomaticMessageTrigger.PollStarted,
        BotMessageKeys.PollProgress => AutomaticMessageTrigger.PollProgress,
        BotMessageKeys.PollEnd => AutomaticMessageTrigger.PollEnded,
        BotMessageKeys.PollTerminated => AutomaticMessageTrigger.PollTerminated,
        BotMessageKeys.PollArchived => AutomaticMessageTrigger.PollArchived,
        "broadcast" => AutomaticMessageTrigger.Timer,
        _ => null,
    };

    private bool SelectRule(BotMessageOption? target, ScheduledBroadcastItemViewModel? row = null)
    {
        if (target is null || _changingRule) return false;
        if (target == _activeOption) return true;
        _changingRule = true;
        try
        {
            if (!ConfirmDraft("переходом к другому сообщению"))
            {
                OnPropertyChanged(nameof(SelectedOtherOption));
                OnPropertyChanged(nameof(ListedBroadcast));
                return false;
            }
            _activeOption = target;
            OnPropertyChanged(nameof(SelectedOption));
            Load(row);
            return true;
        }
        finally { _changingRule = false; }
    }

    private bool ConfirmDraft(string action)
    {
        return !HasUnsavedChanges || _prompt.Ask(UnsavedChangesSubject, action) switch
        {
            UnsavedChangesDecision.Save => SaveDraft(reload: false),
            UnsavedChangesDecision.Discard => true,
            _ => false,
        };
    }

    private void Load(ScheduledBroadcastItemViewModel? row = null)
    {
        _loading = true;
        _saved = IsBroadcast ? Rule.Read() with { Enabled = _scheduler.AutomaticStartEnabled } : Rule.Read();
        Image = OverlayImageChoice.Stored(_saved.ImageId);
        Enabled = _saved.Enabled;
        Template = _saved.Text;
        Interval = FormatInterval(_saved.Interval);
        // При выборе из списка не заменяем контейнер строки в ходе WPF SelectionChanged.
        if (row is null) LoadBroadcasts();
        else SelectedBroadcast = row;
        LoadBroadcastProfileChoices();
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
        OnPropertyChanged(nameof(ListedBroadcast));
        OnPropertyChanged(nameof(SelectedOtherOption));
        OnPropertyChanged(nameof(IsSingleMessage));
        OnPropertyChanged(nameof(SaveLabel));
        OnPropertyChanged(nameof(IsFarewell));
        OnPropertyChanged(nameof(Placeholders));
        OnPropertyChanged(nameof(Preview));
        RefreshRuntime();
        NotifyDraft();
    }

    private void RefreshRuntime()
    {
        var configured = _platforms.All.Where(platform => platform.IsConnected).Select(platform => platform.Id).ToHashSet();
        var profiles = _profiles.Load();
        var profile = profiles.Profiles.FirstOrDefault(item => item.Id == profiles.LastAppliedProfileId);
        if (_effectiveProfileId != profile?.Id)
        {
            _effectiveProfileId = profile?.Id;
            foreach (var item in Broadcasts) UpdateSummary(item);
        }
        switch (Rule.Audience)
        {
            case BotMessageAudience.ProfileTargets:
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

        OnPropertyChanged(nameof(TimerLabel));
        OnPropertyChanged(nameof(CanManageManualSchedule));
        StartManualScheduleCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ConditionHint));
        var selected = SelectedBroadcast;
        OnPropertyChanged(nameof(NextScheduledSend));
        OnPropertyChanged(nameof(SendHint));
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
        OnPropertyChanged(nameof(ListedBroadcast));
        RefreshProfileChips();
        OnPropertyChanged(nameof(Preview));
        if (!_loading) RefreshRuntime();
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
        OnPropertyChanged(nameof(NextScheduledSend));
        OnPropertyChanged(nameof(SendHint));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
        SendNowCommand.NotifyCanExecuteChanged();
        StartManualScheduleCommand.NotifyCanExecuteChanged();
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

    private bool SaveDraft(bool reload = true)
    {
        if (!HasUnsavedChanges)
        {
            return true;
        }

        if (Rule.Save is not { } save)
        {
            return SaveBroadcastDraft(reload);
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
            if (!save(_saved, new(Enabled, Template, interval, Image?.Commit())))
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

        if (reload) Load();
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

    private bool CanSendNow() => IsBroadcast && SelectedBroadcast is not null && SendHint is null;

    private bool CanStartManualSchedule() => CanManageManualSchedule && !HasUnsavedChanges
        && BroadcastChannelSelection.Resolve(_broadcastState, _platforms) is not null;

    [RelayCommand(CanExecute = nameof(CanStartManualSchedule))]
    private void StartManualSchedule()
    {
        var channel = BroadcastChannelSelection.Resolve(_broadcastState, _platforms);
        if (channel is null || !CanStartManualSchedule()
            || !_dialogs.Confirm("Запуск рассылки", "Начать регулярную отправку сохранённых сообщений по расписанию?")
            || !CanStartManualSchedule() || channel != BroadcastChannelSelection.Resolve(_broadcastState, _platforms))
        {
            return;
        }

        _scheduler.Start(channel);
        RefreshRuntime();
    }

    [RelayCommand(CanExecute = nameof(CanSendNow))]
    private Task SendNowAsync() => SelectedBroadcast is { } item
        ? _scheduler.ManualSendAsync(item.Id)
        : Task.CompletedTask;

    [RelayCommand]
    private void AddBroadcast()
    {
        if (!TryOpen("broadcast")) return;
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

        foreach (var source in _scheduler.GetConfiguredMessages())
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
        _profileNames = _profiles.Load().Profiles.DistinctBy(profile => profile.Id)
            .ToDictionary(profile => profile.Id, profile => profile.Name);
        RefreshProfileChips();
        foreach (var item in Broadcasts) UpdateSummary(item);
    }

    private void RefreshProfileChips()
    {
        var ids = SelectedBroadcast?.BroadcastProfileIds ?? [];
        var available = _profileNames.OrderBy(pair => pair.Value, StringComparer.CurrentCultureIgnoreCase)
            .Select(pair => ((Guid?)pair.Key, pair.Value));
        var missing = ids.Where(id => !_profileNames.ContainsKey(id)).Select(id => ((Guid?)id, "Профиль удалён"));
        var labels = available.Concat(missing).Prepend(((Guid?)null, "Все профили")).ToArray();
        if (!ProfileChips.Select(chip => (chip.Id, chip.Name)).SequenceEqual(labels))
            ProfileChips = [.. labels.Select(pair => new BroadcastProfileChip(pair.Item1, pair.Item2, ToggleProfile))];
        foreach (var chip in ProfileChips)
            chip.Select(chip.Id is { } id ? ids.Contains(id) : ids.Length == 0);
        OnPropertyChanged(nameof(ConditionHint));
    }

    private bool MatchesActiveProfile(ScheduledBroadcastItemViewModel item) => item.BroadcastProfileIds.Length == 0
        || _effectiveProfileId is { } active && item.BroadcastProfileIds.Contains(active);

    private void AttachBroadcast(ScheduledBroadcastItemViewModel item)
    {
        UpdateSummary(item);
        item.PropertyChanged += OnBroadcastChanged;
    }

    private void UpdateSummary(ScheduledBroadcastItemViewModel item)
    {
        var scope = item.BroadcastProfileIds.Length == 0 ? "Все профили" : string.Join(", ",
            item.BroadcastProfileIds.Select(id => _profileNames.GetValueOrDefault(id, "Профиль удалён")));
        item.UpdateSummary(scope, MatchesActiveProfile(item));
    }

    private void OnBroadcastChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ScheduledBroadcastItemViewModel.RailHint) or nameof(ScheduledBroadcastItemViewModel.ScheduleSummary) or nameof(ScheduledBroadcastItemViewModel.StateLabel) or nameof(ScheduledBroadcastItemViewModel.ScopeLabel) or nameof(ScheduledBroadcastItemViewModel.DisplayName)) return;
        if (sender is ScheduledBroadcastItemViewModel item && e.PropertyName is nameof(item.Interval) or nameof(item.Enabled) or nameof(item.BroadcastProfileIds) or nameof(item.MessageTemplate))
            UpdateSummary(item);
        if (e.PropertyName == nameof(ScheduledBroadcastItemViewModel.BroadcastProfileIds))
        {
            RefreshProfileChips();
        }
        if (e.PropertyName == nameof(ScheduledBroadcastItemViewModel.MessageTemplate))
        {
            OnPropertyChanged(nameof(Preview));
        }
        if (!_loading && e.PropertyName is nameof(ScheduledBroadcastItemViewModel.Enabled) or nameof(ScheduledBroadcastItemViewModel.BroadcastProfileIds)) RefreshRuntime();
        NotifyDraft();
    }

    private string SerializeBroadcasts() => string.Join('\n', Broadcasts.Select(item =>
        $"{item.Id:N}|{item.Name}|{item.Enabled}|{item.Interval}|{item.ShowInOverlay}|{item.Image?.Id}:{item.Image?.IsPending}|{string.Join(',', item.BroadcastProfileIds)}|{item.MessageTemplate}"));

    private bool SaveBroadcastDraft(bool reload)
    {
        var values = new List<ScheduledBroadcastMessage>(Broadcasts.Count);
        foreach (var item in Broadcasts)
        {
            if (!int.TryParse(item.Interval, NumberStyles.Integer, CultureInfo.InvariantCulture, out var interval)
                || interval < 1 || interval > BroadcastScheduler.MaximumIntervalMinutes)
            {
                SelectedBroadcast = item;
                Notice = $"Для «{item.DisplayName}» укажите целый интервал от 1 до {BroadcastScheduler.MaximumIntervalMinutes} минут.";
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
            foreach (var item in Broadcasts) item.Image?.Commit();
            if (!_scheduler.SaveScheduleControls(Enabled, values))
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
        if (reload) Load();
        Notice = "Сохранено.";
        _ = _events.PublishAsync(new BroadcastScheduleSettingsChanged());
        return true;
    }

    [RelayCommand]
    private void OpenProfileTargets()
    {
        var ids = SelectedBroadcast?.BroadcastProfileIds ?? [];
        var id = ids.Length switch
        {
            0 => _effectiveProfileId,
            1 when _profileNames.ContainsKey(ids[0]) => ids[0],
            _ when _effectiveProfileId is { } active && ids.Contains(active) => active,
            _ => null,
        };
        _navigation.OpenProfileTargets(id);
    }

    [RelayCommand]
    private void OpenFarewellCommand() => _navigation.OpenCommand("пока");

    public Task<bool> TrySaveUnsavedChangesAsync() => Task.FromResult(TrySaveDraft());

    internal bool TrySaveDraft() => ShowRuleEditor && RuleEditor is not null ? RuleEditor.TrySave() : SaveDraft();

    public void DiscardUnsavedChanges()
    {
        if (ShowRuleEditor && RuleEditor is not null) RuleEditor.Discard();
        else Load();
    }

    public void Dispose()
    {
        if (RuleEditor is not null) RuleEditor.PropertyChanged -= OnRuleEditorChanged;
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

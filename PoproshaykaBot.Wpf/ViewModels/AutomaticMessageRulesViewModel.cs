using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class AutomaticMessageRulesViewModel(
    AutomaticMessageStore store, ChannelCatalogStore catalog, BroadcastProfilesStore profiles,
    BroadcastScheduler scheduler, IUnsavedChangesPrompt prompt, IDialogService dialogs,
    SettingsManager settings, PollsStore polls) : ObservableObject
{
    public sealed record Choice<T>(T Value, string Label);
    public sealed record Row(AutomaticMessageRule Rule, string Summary, string Excerpt);

    public sealed partial class Group(AutomaticMessageEvent @event, Row[] rows, bool expanded) : ObservableObject
    {
        public AutomaticMessageEvent Event { get; } = @event;
        public Row[] Rows { get; } = rows;
        [ObservableProperty] private bool _isExpanded = expanded;
    }

    public sealed partial class Option<T>(T value, string label, bool selected, Action changed) : ObservableObject
    {
        public T Value { get; } = value;
        public string Label { get; } = label;
        [ObservableProperty] private bool _isSelected = selected;
        partial void OnIsSelectedChanged(bool value) => changed();
    }

    private AutomaticMessageRule? _saved;
    private bool _loading;
    private static readonly Guid NewBlock = Guid.Empty;
    private readonly Dictionary<AutomaticMessageTrigger, BotMessageRule> _examples = BotMessageRule.Create(settings, polls)
        .Where(rule => AutoMessagesPageViewModel.TriggerForKey(rule.Key) is not null)
        .ToDictionary(rule => AutoMessagesPageViewModel.TriggerForKey(rule.Key)!.Value);

    public IReadOnlyList<AutomaticMessageEvent> Events => AutomaticMessageCatalog.Events;
    public IReadOnlyList<Choice<AutomaticMessageUnavailable>> AvailabilityChoices { get; } =
    [
        new(AutomaticMessageUnavailable.Skip, "Пропустить"),
        new(AutomaticMessageUnavailable.WaitForChat, "Ждать чат до окончания этого эфира"),
    ];

    [ObservableProperty] private IReadOnlyList<Group> _groups = [];
    [ObservableProperty] private IReadOnlyList<Choice<Guid?>> _profileFilters = [];
    [ObservableProperty] private Guid? _filterProfile;
    [ObservableProperty] private AutomaticMessageRule? _draft;
    [ObservableProperty] private AutomaticMessageEvent? _selectedEvent;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private string? _output;
    [ObservableProperty] private string _interval = string.Empty;
    [ObservableProperty] private bool _requireTwitch;
    [ObservableProperty] private bool _useForBye;
    [ObservableProperty] private bool _otherwise;
    [ObservableProperty] private Guid? _block;
    [ObservableProperty] private AutomaticMessageUnavailable _availability;
    [ObservableProperty] private OverlayImageChoice? _image;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private IReadOnlyList<string> _outputs = [];
    [ObservableProperty] private IReadOnlyList<Choice<Guid?>> _blockChoices = [];
    [ObservableProperty] private IReadOnlyList<Option<Guid>> _profileChoices = [];
    [ObservableProperty] private IReadOnlyList<Option<StreamingPlatform>> _sourcePlatforms = [];
    [ObservableProperty] private IReadOnlyList<Option<ChannelKey>> _sourceChannels = [];
    [ObservableProperty] private IReadOnlyList<Option<AutomaticMessageDestination>> _destinations = [];

    public bool HasDraft => Draft is not null;
    public bool IsObs => SelectedEvent?.Trigger == AutomaticMessageTrigger.ObsOutputStopped;
    public bool IsTimer => SelectedEvent?.Trigger == AutomaticMessageTrigger.Timer;
    public bool HasInterval => IsTimer || SelectedEvent?.Trigger == AutomaticMessageTrigger.PollProgress;
    public bool HasSource => SelectedEvent is { Trigger: not AutomaticMessageTrigger.Timer };
    public bool CanDesignate => SelectedEvent?.Trigger == AutomaticMessageTrigger.ViewerFarewell;
    public bool HasBlock => Block is not null;
    public bool HasRules => Groups.Count != 0;
    public bool CanDelete => _saved is not null;
    public bool CanCopy => _saved is not null;
    public bool CanMove => _saved is { AlternativeBlockId: not null, Otherwise: false } && !HasUnsavedChanges;
    public bool HasUnsavedChanges { get; private set; }
    public string UnsavedChangesSubject => "Изменено правило автосообщения.";
    public string Preview => string.IsNullOrWhiteSpace(Text)
        ? Image is null ? "Текст пуст." : "Будет показано изображение."
        : MessageTemplate.For(Text).WithValues(Examples(SelectedEvent?.Trigger)).Render();
    public string? Placeholders => Examples(SelectedEvent?.Trigger) is { Count: > 0 } values
        ? string.Join(", ", values.Keys.Select(key => $"{{{key}}}")) : null;

    partial void OnFilterProfileChanged(Guid? value) { if (!_loading) Refresh(); }
    partial void OnSelectedEventChanged(AutomaticMessageEvent? value)
    {
        foreach (var property in new[] { nameof(IsObs), nameof(IsTimer), nameof(HasInterval), nameof(HasSource), nameof(CanDesignate), nameof(Placeholders), nameof(Preview) })
        {
            OnPropertyChanged(property);
        }
        if (!_loading && Draft is not null)
        {
            var destinations = Selected(Destinations);
            LoadDestinations(destinations);
            LoadBlocks();
        }
        Changed();
    }
    partial void OnNameChanged(string value) => Changed();
    partial void OnEnabledChanged(bool value) => Changed();
    partial void OnTextChanged(string value) { OnPropertyChanged(nameof(Preview)); Changed(); }
    partial void OnOutputChanged(string? value) => Changed();
    partial void OnIntervalChanged(string value) => Changed();
    partial void OnRequireTwitchChanged(bool value) => Changed();
    partial void OnUseForByeChanged(bool value) => Changed();
    partial void OnOtherwiseChanged(bool value) => Changed();
    partial void OnBlockChanged(Guid? value) { OnPropertyChanged(nameof(HasBlock)); Changed(); }
    partial void OnAvailabilityChanged(AutomaticMessageUnavailable value) => Changed();
    partial void OnImageChanged(OverlayImageChoice? value) { OnPropertyChanged(nameof(Preview)); Changed(); }

    private void Changed()
    {
        if (!_loading && !HasUnsavedChanges)
        {
            HasUnsavedChanges = true;
            Status = "Есть несохранённые изменения.";
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanMove));
        }
    }

    public void Refresh(AutomaticMessageTrigger? expand = null)
    {
        var saved = store.Load();
        var choices = new[] { new Choice<Guid?>(null, "Все профили") }
            .Concat(profiles.Load().Profiles.Select(profile => new Choice<Guid?>(profile.Id, profile.Name))).ToArray();
        if (!ProfileFilters.SequenceEqual(choices))
        {
            var selection = FilterProfile;
            _loading = true;
            ProfileFilters = choices;
            FilterProfile = choices.Any(choice => choice.Value == selection) ? selection : null;
            _loading = false;
        }
        var open = Groups.Where(group => group.IsExpanded).Select(group => group.Event.Trigger).ToHashSet();
        var rows = saved.Rules.Where(rule => FilterProfile is null || rule.Conditions.Profiles.Length == 0
            || rule.Conditions.Profiles.Contains(FilterProfile.Value)).ToLookup(rule => rule.Trigger);
        Groups = Events.Where(@event => rows.Contains(@event.Trigger) || @event.Trigger == expand)
            .Select(@event => new Group(@event, rows[@event.Trigger].GroupBy(rule => rule.AlternativeBlockId ?? rule.Id)
                .SelectMany(block => block).Select(rule => Describe(rule, saved.Rules)).ToArray(),
                open.Contains(@event.Trigger) || @event.Trigger == expand)).ToArray();
        OnPropertyChanged(nameof(HasRules));
    }

    [RelayCommand]
    private void Open(Row row)
    {
        if (ConfirmDraft()) StartEditing(row.Rule, row.Rule);
    }

    public void Open(AutomaticMessageTrigger trigger)
    {
        if (!ConfirmDraft()) return;
        Refresh(trigger);
        if (Groups.FirstOrDefault(group => group.Event.Trigger == trigger)?.Rows.FirstOrDefault() is { } row)
            StartEditing(row.Rule, row.Rule);
    }

    internal void ShowObsExample()
    {
        Refresh(AutomaticMessageTrigger.ObsOutputStopped);
        StartEditing(new()
        {
            Name = "Приглашение на игровую часть",
            Trigger = AutomaticMessageTrigger.ObsOutputStopped,
            ObsOutputName = "Образовательный эфир",
            Conditions = new() { RequirePrimaryTwitchOutput = true },
            Text = "Переходим к игровой части! Продолжение на нашем игровом канале.",
            Destinations = [new(AutomaticMessageDestinationKind.SourceChat)],
        }, null);
    }

    [RelayCommand]
    private void Add()
    {
        if (!ConfirmDraft()) return;
        StartEditing(new()
        {
            Trigger = AutomaticMessageTrigger.FirstViewerMessage,
            Destinations = [new(AutomaticMessageDestinationKind.SourceChat)],
        }, null);
    }

    [RelayCommand]
    private void Copy()
    {
        if (Draft is null || !ConfirmDraft()) return;
        var rule = _saved ?? Draft;
        StartEditing(rule with
        {
            Id = Guid.NewGuid(), Name = rule.Name + " (копия)", AlternativeBlockId = null, Otherwise = false,
            PreserveLegacyChatComposition = false,
        }, null);
    }

    [RelayCommand]
    private void Cancel() => StartEditing(_saved, _saved);

    [RelayCommand]
    private void Delete()
    {
        if (_saved is not { } saved || !dialogs.Confirm("Удалить правило?", $"Правило «{saved.Name}» будет удалено.")) return;
        store.Mutate(data => data.Rules.RemoveAll(rule => rule.Id == saved.Id));
        scheduler.RefreshSchedule();
        StartEditing(null, null);
        Refresh(saved.Trigger);
        Status = "Правило удалено.";
    }

    [RelayCommand]
    private void Move(string direction)
    {
        if (_saved is not { AlternativeBlockId: { } block } saved || HasUnsavedChanges) return;
        var delta = string.Equals(direction, "up", StringComparison.Ordinal) ? -1 : 1;
        store.Mutate(data =>
        {
            var members = data.Rules.Where(rule => rule.Trigger == saved.Trigger && rule.AlternativeBlockId == block).ToArray();
            var index = Array.FindIndex(members, rule => rule.Id == saved.Id);
            if (index < 0 || index + delta < 0 || index + delta >= members.Length
                || members[index].Otherwise || members[index + delta].Otherwise) return;
            var from = data.Rules.IndexOf(members[index]);
            var to = data.Rules.IndexOf(members[index + delta]);
            (data.Rules[from], data.Rules[to]) = (data.Rules[to], data.Rules[from]);
        });
        Refresh(saved.Trigger);
    }

    [RelayCommand]
    private void Save() => TrySave();

    public bool TrySave()
    {
        if (Draft is not { } draft || SelectedEvent is not { } @event) return true;
        var destinations = Selected(Destinations);
        int? seconds = null;
        if (HasInterval)
        {
            var min = IsTimer ? 60 : 15;
            var max = IsTimer ? BroadcastScheduler.MaximumIntervalMinutes * 60 : 3600;
            if (!int.TryParse(Interval, NumberStyles.Integer, CultureInfo.CurrentCulture, out var interval)
                || interval < min || interval > max || (IsTimer && interval % 60 != 0))
                return Error(IsTimer ? "Введите интервал в секундах, кратный минуте." : "Введите интервал от 15 до 3600 секунд.");
            seconds = interval;
        }
        if (string.IsNullOrWhiteSpace(Name)) return Error("Укажите название правила.");
        if (IsObs && string.IsNullOrWhiteSpace(Output)) return Error("Выберите выход OBS.");
        if (destinations.Length == 0) return Error("Выберите хотя бы одного адресата.");
        var block = !IsTimer && Block == NewBlock ? Guid.NewGuid() : IsTimer ? null : Block;
        var fallback = block is not null && Otherwise;
        try
        {
            var saved = draft with
            {
                Trigger = @event.Trigger, Name = Name.Trim(), Enabled = Enabled, Text = Text,
                ImageId = Image?.Commit(), ObsOutputName = IsObs ? Output : null, IntervalSeconds = seconds,
                Unavailable = Availability, Destinations = destinations, AlternativeBlockId = block, Otherwise = fallback,
                PreserveLegacyChatComposition = draft.Trigger == @event.Trigger && draft.PreserveLegacyChatComposition,
                Conditions = fallback ? new() : new()
                {
                    Profiles = Selected(ProfileChoices), SourcePlatforms = HasSource ? Selected(SourcePlatforms) : [],
                    SourceChannels = HasSource ? Selected(SourceChannels) : [], RequirePrimaryTwitchOutput = IsObs && RequireTwitch,
                    RequireActiveSourceChannel = draft.Trigger == @event.Trigger && draft.Conditions.RequireActiveSourceChannel,
                },
            };
            if (fallback && store.Load().Rules.Any(rule => rule.Id != saved.Id && rule.Trigger == saved.Trigger && rule.AlternativeBlockId == block && rule.Otherwise))
                return Error("В этом блоке уже есть запасное правило «Иначе».");
            store.Mutate(data =>
            {
                var previous = data.Rules.FindIndex(rule => rule.Id == saved.Id);
                if (previous >= 0) data.Rules.RemoveAt(previous);
                var sameBlock = block is not null && draft.AlternativeBlockId == block && draft.Trigger == saved.Trigger
                    && draft.Otherwise == saved.Otherwise;
                var beforeFallback = data.Rules.FindIndex(rule => block is not null && rule.Trigger == saved.Trigger
                    && rule.AlternativeBlockId == block && rule.Otherwise);
                var at = previous >= 0 && (sameBlock || block is null)
                    ? previous : !saved.Otherwise && beforeFallback >= 0 ? beforeFallback : data.Rules.Count;
                data.Rules.Insert(at, saved);
                if (CanDesignate && UseForBye) data.FarewellCommandRuleId = saved.Id;
                else if (data.FarewellCommandRuleId == saved.Id) data.FarewellCommandRuleId = null;
            });
            scheduler.RefreshSchedule();
            StartEditing(saved, saved);
            Refresh(saved.Trigger);
            Status = "Правило сохранено.";
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Error("Не удалось сохранить правило. Проверьте доступ к папке настроек и попробуйте ещё раз.");
        }
    }

    public void Discard() => StartEditing(_saved, _saved);

    public bool ConfirmDraft() => !HasUnsavedChanges || prompt.Ask(UnsavedChangesSubject, "переходом к другому правилу") switch
    {
        UnsavedChangesDecision.Save => TrySave(),
        UnsavedChangesDecision.Discard => true,
        _ => false,
    };

    private bool Error(string message)
    {
        Status = message;
        return false;
    }

    private void StartEditing(AutomaticMessageRule? rule, AutomaticMessageRule? saved)
    {
        _loading = true;
        _saved = saved;
        Draft = rule;
        SelectedEvent = rule is null ? null : AutomaticMessageCatalog.Find(rule.Trigger);
        Name = rule?.Name ?? string.Empty;
        Enabled = rule?.Enabled == true;
        Text = rule?.Text ?? string.Empty;
        Interval = rule?.IntervalSeconds?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        var entries = catalog.Load().Channels;
        Outputs = [.. entries.Select(entry => entry.ObsOutputName).Append(rule?.ObsOutputName)
            .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)];
        Output = rule?.ObsOutputName;
        RequireTwitch = rule?.Conditions.RequirePrimaryTwitchOutput == true;
        UseForBye = rule is not null && store.Load().FarewellCommandRuleId == rule.Id;
        Otherwise = rule?.Otherwise == true;
        Availability = rule?.Unavailable ?? AutomaticMessageUnavailable.Skip;
        Image = OverlayImageChoice.Stored(rule?.ImageId);
        var savedProfiles = profiles.Load().Profiles;
        ProfileChoices = savedProfiles.Select(profile => new Option<Guid>(profile.Id, profile.Name,
                rule?.Conditions.Profiles.Contains(profile.Id) == true, Changed))
            .Concat((rule?.Conditions.Profiles ?? []).Where(id => !savedProfiles.Exists(profile => profile.Id == id))
                .Select(id => new Option<Guid>(id, "Удалённый профиль", true, Changed))).ToArray();
        SourcePlatforms = Enum.GetValues<StreamingPlatform>().Where(platform => platform is StreamingPlatform.Twitch or StreamingPlatform.YouTube)
            .Select(platform => new Option<StreamingPlatform>(platform, platform.ToString(),
                rule?.Conditions.SourcePlatforms.Contains(platform) == true, Changed)).ToArray();
        SourceChannels = entries.Select(entry => entry.Key).Concat(rule?.Conditions.SourceChannels ?? []).Distinct()
            .Select(channel => new Option<ChannelKey>(channel, Label(channel), rule?.Conditions.SourceChannels.Contains(channel) == true, Changed)).ToArray();
        LoadDestinations(rule?.Destinations ?? []);
        LoadBlocks();
        Block = rule?.AlternativeBlockId;
        Status = null;
        HasUnsavedChanges = rule is not null && saved is null;
        _loading = false;
        OnPropertyChanged(nameof(HasDraft));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(CanCopy));
        OnPropertyChanged(nameof(CanMove));
    }

    private void LoadDestinations(AutomaticMessageDestination[] selected)
    {
        var standard = new List<AutomaticMessageDestination>
        {
            new(AutomaticMessageDestinationKind.ProfileChats), new(AutomaticMessageDestinationKind.ConnectedChats),
            new(AutomaticMessageDestinationKind.Overlay),
        };
        if (SelectedEvent?.HasSourceChat == true) standard.Insert(0, new(AutomaticMessageDestinationKind.SourceChat));
        Destinations = standard.Concat(catalog.Load().Channels.Select(entry => new AutomaticMessageDestination(
                AutomaticMessageDestinationKind.Channel, entry.Key)))
            .Concat(selected.Where(destination => destination.Kind != AutomaticMessageDestinationKind.SourceChat || SelectedEvent?.HasSourceChat == true))
            .Distinct().Select(destination => new Option<AutomaticMessageDestination>(destination,
                DescribeDestination(destination), selected.Contains(destination), Changed)).ToArray();
    }

    private void LoadBlocks()
    {
        BlockChoices = [new(null, "Самостоятельное правило"), new(NewBlock, "Создать блок альтернатив"), .. store.Load().Rules
            .Where(rule => rule.Trigger == SelectedEvent?.Trigger && rule.AlternativeBlockId is not null)
            .GroupBy(rule => rule.AlternativeBlockId)
            .Select(group => new Choice<Guid?>(group.Key, group.First().Name))];
        if (Block is { } old && !BlockChoices.Any(choice => choice.Value == old)) Block = null;
    }

    private Row Describe(AutomaticMessageRule rule, IReadOnlyList<AutomaticMessageRule> rules)
    {
        var parts = new List<string>();
        if (!rule.Enabled) parts.Add("Выключено");
        if (rule.AlternativeBlockId is { } block)
        {
            var members = rules.Where(item => item.Trigger == rule.Trigger && item.AlternativeBlockId == block).ToList();
            parts.Add($"{members[0].Name} · {(rule.Otherwise ? "Иначе" : $"Порядок {members.IndexOf(rule) + 1}")}");
        }
        if (rule.ObsOutputName is { } output) parts.Add(output);
        if (rule.Conditions.RequirePrimaryTwitchOutput) parts.Add("Twitch в эфире");
        if (rule.IntervalSeconds is { } seconds) parts.Add($"{seconds} сек");
        if (rule.Conditions.Profiles.Length > 0)
            parts.Add(string.Join(", ", rule.Conditions.Profiles.Select(id => ProfileFilters.FirstOrDefault(filter => filter.Value == id)?.Label ?? "Удалённый профиль")));
        parts.AddRange(rule.Conditions.SourceChannels.Select(Label));
        parts.AddRange(rule.Conditions.SourcePlatforms.Select(platform => platform.ToString()));
        parts.AddRange(rule.Destinations.Select(DescribeDestination));
        return new(rule, string.Join(" · ", parts), rule.Text.ReplaceLineEndings(" "));
    }

    private string DescribeDestination(AutomaticMessageDestination destination) => destination.Kind switch
    {
        AutomaticMessageDestinationKind.SourceChat => "В тот же чат",
        AutomaticMessageDestinationKind.ProfileChats => "Чаты активного профиля",
        AutomaticMessageDestinationKind.ConnectedChats => "Подключённые чаты",
        AutomaticMessageDestinationKind.Overlay => "Оверлей OBS",
        AutomaticMessageDestinationKind.Channel when destination.Channel is { } channel => Label(channel),
        _ => "Адресат недоступен",
    };

    private string Label(ChannelKey channel) => $"{channel.Platform} · {catalog.ResolveDisplayName(channel) ?? channel.ChannelId}";

    private static T[] Selected<T>(IEnumerable<Option<T>> options) =>
        options.Where(option => option.IsSelected).Select(option => option.Value).ToArray();

    private IReadOnlyDictionary<string, string>? Examples(AutomaticMessageTrigger? trigger) =>
        trigger is { } value ? _examples.GetValueOrDefault(value)?.ExampleValues : null;
}

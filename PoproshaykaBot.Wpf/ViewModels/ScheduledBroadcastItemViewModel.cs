using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Broadcast;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class ScheduledBroadcastItemViewModel : ObservableObject
{
    public ScheduledBroadcastItemViewModel(ScheduledBroadcastMessage source)
    {
        Id = source.Id == Guid.Empty ? Guid.NewGuid() : source.Id;
        _name = source.Name;
        _enabled = source.Enabled;
        _interval = source.IntervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _messageTemplate = source.MessageTemplate;
        _showInOverlay = source.ShowInOverlay;
        _broadcastProfileId = source.BroadcastProfileId;
    }

    public Guid Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _name;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private string _interval;

    [ObservableProperty]
    private string _messageTemplate;

    [ObservableProperty]
    private bool _showInOverlay;

    [ObservableProperty]
    private Guid? _broadcastProfileId;

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Без названия" : Name;

    public string ScopeLabel { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string StateLabel { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string RailHint { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string ScheduleSummary => $"{Interval} мин · {ScopeLabel} · {StateLabel}";

    internal void UpdateSummary(string? profileName, Guid? appliedProfileId)
    {
        ScopeLabel = profileName ?? "Профиль удалён";
        var scope = BroadcastProfileId is null ? "Без ограничения по профилю"
            : profileName is null ? ScopeLabel : $"Только «{profileName}»";
        RailHint = Enabled ? scope : $"Выключена · {scope}";
        StateLabel = !Enabled ? "Выключена" : BroadcastProfileId is { } id && id != appliedProfileId
            ? "Ждёт профиль" : "В расписании";
        OnPropertyChanged(nameof(ScheduleSummary));
    }

    public ScheduledBroadcastMessage ToSettings(int interval) => new()
    {
        Id = Id,
        Name = string.IsNullOrWhiteSpace(Name) ? "Рассылка" : Name.Trim(),
        Enabled = Enabled,
        IntervalMinutes = interval,
        MessageTemplate = MessageTemplate.Trim(),
        ShowInOverlay = ShowInOverlay,
        BroadcastProfileId = BroadcastProfileId,
    };
}

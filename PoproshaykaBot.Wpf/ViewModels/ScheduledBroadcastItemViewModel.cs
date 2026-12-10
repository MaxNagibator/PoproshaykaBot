using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Broadcast;

using PoproshaykaBot.Wpf.Infrastructure;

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
        _image = OverlayImageChoice.Stored(source.OverlayImageId);
        _showInOverlay = source.ShowInOverlay;
        _broadcastProfileIds = [.. source.BroadcastProfileIds.Distinct().Order()];
    }

    [ObservableProperty]
    private OverlayImageChoice? _image;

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
    private Guid[] _broadcastProfileIds;

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Без названия" : Name;

    public string ScopeLabel { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string StateLabel { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string RailHint { get; private set => SetProperty(ref field, value); } = string.Empty;
    public string ScheduleSummary => $"{Interval} мин · {ScopeLabel} · {StateLabel}";

    internal void UpdateSummary(string scope, bool matches)
    {
        ScopeLabel = scope;
        StateLabel = !Enabled ? "Выключена" : string.IsNullOrWhiteSpace(MessageTemplate) ? "Нет текста"
            : matches ? "В расписании" : "Ждёт профиль";
        RailHint = StateLabel == "В расписании" ? scope : $"{StateLabel} · {scope}";
        OnPropertyChanged(nameof(ScheduleSummary));
    }

    public ScheduledBroadcastMessage ToSettings(int interval) => new()
    {
        Id = Id,
        Name = string.IsNullOrWhiteSpace(Name) ? "Рассылка" : Name.Trim(),
        Enabled = Enabled,
        IntervalMinutes = interval,
        MessageTemplate = MessageTemplate.Trim(),
        OverlayImageId = Image?.Id,
        ShowInOverlay = ShowInOverlay,
        BroadcastProfileIds = [.. BroadcastProfileIds],
    };
}

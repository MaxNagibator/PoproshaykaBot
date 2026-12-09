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

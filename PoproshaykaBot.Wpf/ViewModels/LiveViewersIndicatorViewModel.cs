using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class LiveViewersIndicatorViewModel : ObservableObject, IDisposable
{
    private readonly IChatPlatformRegistry _platformRegistry;
    private readonly IReadOnlyDictionary<StreamingPlatform, IPlatformChannelMonitor> _monitors;
    private readonly ChannelCatalogStore? _catalogStore;
    private readonly IReadOnlyList<IPlatformEnablementSource> _enablementSources;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly List<IDisposable> _subscriptions = [];
    private bool _disposed;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private string _shortText = string.Empty;

    [ObservableProperty]
    private StatusSeverity _severity = StatusSeverity.None;

    [ObservableProperty]
    private string _tooltip = string.Empty;

    [ObservableProperty]
    private int _onlineCount;

    [ObservableProperty]
    private int _totalViewers;

    public LiveViewersIndicatorViewModel(
        IChatPlatformRegistry platformRegistry,
        IEventBus eventBus,
        IUiDispatcher uiDispatcher,
        IEnumerable<IPlatformChannelMonitor>? channelMonitors = null,
        ChannelCatalogStore? catalogStore = null,
        YouTubeSettingsStore? youtubeSettings = null,
        IEnumerable<IPlatformEnablementSource>? enablementSources = null)
    {
        ArgumentNullException.ThrowIfNull(platformRegistry);
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _platformRegistry = platformRegistry;
        _uiDispatcher = uiDispatcher;
        _monitors = (channelMonitors ?? []).ToDictionary(static m => m.Platform);
        _catalogStore = catalogStore;
        _enablementSources = PlatformEnablementSources.BuildList(enablementSources, youtubeSettings);

        _subscriptions.Add(eventBus.SubscribeOnUi<StreamWentOnline>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<StreamWentOffline>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<StreamMetadataResolved>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<ViewerSampleObserved>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChannelMonitoringStateChanged>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<ActiveChannelChanged>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformConnectionChanged>(_ => Refresh()));
        _subscriptions.Add(eventBus.SubscribeOnUi<YouTubeActiveBroadcastChanged>(_ => Refresh()));

        if (_catalogStore is not null)
        {
            _catalogStore.Changed += OnCatalogChanged;
        }

        foreach (var source in _enablementSources)
        {
            source.Changed += OnEnablementSourceChanged;
        }

        Refresh();
    }

    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        var summary = LiveStreamSummaryCalculator.Compute(_platformRegistry, _monitors, _catalogStore);
        OnlineCount = summary.OnlineCount;
        TotalViewers = summary.TotalViewers;

        if (summary.OnlineCount <= 0)
        {
            IsVisible = false;
            ShortText = string.Empty;
            Severity = StatusSeverity.None;
            Tooltip = string.Empty;
            return;
        }

        IsVisible = true;
        Severity = StatusSeverity.Success;
        ShortText = summary.TotalViewers > 0
            ? summary.OnlineCount > 1
                ? $"Всего: {summary.TotalViewers.ToString("N0", UiCulture.Russian)} зр."
                : $"{summary.TotalViewers.ToString("N0", UiCulture.Russian)} зр."
            : summary.OnlineCount > 1
                ? $"В эфире: {summary.OnlineCount}"
                : "В эфире";
        Tooltip = LiveStreamSummaryCalculator.FormatBreakdownTooltip(
            summary.OnlineCount,
            summary.TotalViewers,
            summary.LivePlatforms.Select(static p => (p.DisplayName, p.ViewerCount)).ToArray());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_catalogStore is not null)
        {
            _catalogStore.Changed -= OnCatalogChanged;
        }

        foreach (var source in _enablementSources)
        {
            source.Changed -= OnEnablementSourceChanged;
        }

        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
    }

    private void OnCatalogChanged(object? sender, EventArgs e) => OnExternalChanged();

    private void OnEnablementSourceChanged() => OnExternalChanged();

    private void OnExternalChanged()
    {
        if (!_disposed)
        {
            _uiDispatcher.Invoke(Refresh);
        }
    }
}

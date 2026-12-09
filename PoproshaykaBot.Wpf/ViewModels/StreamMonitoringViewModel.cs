using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.ViewModels.Settings;

namespace PoproshaykaBot.Wpf.ViewModels;

public sealed partial class StreamMonitoringViewModel : ObservableObject, IDisposable
{
    private readonly IChatPlatformRegistry _platformRegistry;
    private readonly IYouTubeMonitorDiagnostics? _youtubeMonitorDiagnostics;
    private readonly IYouTubeChatDiagnostics? _youtubeChatDiagnostics;
    private readonly IBotConnectionController? _connectionController;
    private readonly IPlatformAuthRegistry? _authRegistry;
    private readonly ChannelCatalogStore? _catalogStore;
    private readonly IUiDispatcher? _uiDispatcher;
    private readonly IReadOnlyList<IPlatformEnablementSource> _enablementSources;
    private readonly Dictionary<StreamingPlatform, PlatformMonitoringGroupViewModel> _groupsByPlatform;
    private readonly List<IDisposable> _subscriptions = [];
    private bool _disposed;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _showPlatformIcons;

    public StreamMonitoringViewModel(
        IEventBus eventBus,
        IChatPlatformRegistry platformRegistry,
        IBotConnectionController? connectionController = null,
        IPlatformAuthRegistry? authRegistry = null,
        ChannelCatalogStore? catalogStore = null,
        IUiDispatcher? uiDispatcher = null,
        YouTubeSettingsStore? youtubeSettings = null,
        IEnumerable<IPlatformEnablementSource>? enablementSources = null,
        IYouTubeMonitorDiagnostics? youtubeMonitorDiagnostics = null,
        IYouTubeChatDiagnostics? youtubeChatDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(platformRegistry);

        _platformRegistry = platformRegistry;
        _connectionController = connectionController;
        _authRegistry = authRegistry;
        _catalogStore = catalogStore;
        _uiDispatcher = uiDispatcher;
        _enablementSources = PlatformEnablementSources.BuildList(enablementSources, youtubeSettings);
        _youtubeMonitorDiagnostics = youtubeMonitorDiagnostics;
        _youtubeChatDiagnostics = youtubeChatDiagnostics;

        var groups = platformRegistry.All
            .Select(static platform => new PlatformMonitoringGroupViewModel(
                platform.Id,
                platform.DisplayName,
                platform.UsesSingleMonitoringRole,
                platform.UsesChatStatusForBotIndicator))
            .ToArray();

        Groups = groups;
        _groupsByPlatform = groups.ToDictionary(static group => group.Platform);

        _subscriptions.Add(eventBus.SubscribeOnUi<StreamMonitoringStatusChanged>(Apply));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChannelMonitoringStateChanged>(ApplyChannelState));
        _subscriptions.Add(eventBus.SubscribeOnUi<BotLifecyclePhaseChanged>(_ => RefreshChatBotStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformConnectionChanged>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatIngestionStarted>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatIngestionStopped>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformChatStatusChanged>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformChatAvailabilityChanged>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformAuthorizationRefreshed>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<ActiveChannelChanged>(e => RefreshChatBotStatus(e.Platform)));
        _subscriptions.Add(eventBus.SubscribeOnUi<YouTubeActiveBroadcastChanged>(e => RefreshChatBotStatus(e.Platform)));

        if (_catalogStore is not null)
        {
            _catalogStore.Changed += OnCatalogChanged;
        }

        foreach (var source in _enablementSources)
        {
            source.Changed += OnEnablementSourceChanged;
        }

        RefreshChatBotStatuses();
    }

    public IReadOnlyList<PlatformMonitoringGroupViewModel> Groups { get; }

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

    private void OnCatalogChanged(object? sender, EventArgs e) => DispatchRefreshChatBotStatuses();

    private void OnEnablementSourceChanged() => DispatchRefreshChatBotStatuses();

    private void DispatchRefreshChatBotStatuses()
    {
        if (_disposed)
        {
            return;
        }

        if (_uiDispatcher is not null)
        {
            _uiDispatcher.Invoke(RefreshChatBotStatuses);
        }
        else
        {
            RefreshChatBotStatuses();
        }
    }

    private void RefreshChatBotStatuses()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var platform in _platformRegistry.All)
        {
            ApplyChatBotStatus(platform);
        }

        RefreshVisibility();
    }

    private void RefreshChatBotStatus(StreamingPlatform platformId)
    {
        if (_disposed || _platformRegistry.Find(platformId) is not { } platform)
        {
            return;
        }

        ApplyChatBotStatus(platform);
        RefreshVisibility();
    }

    private void ApplyChatBotStatus(IChatPlatform platform)
    {
        if (!_groupsByPlatform.TryGetValue(platform.Id, out var group))
        {
            return;
        }

        var active = platform.UsesChannelCatalog ? _catalogStore?.GetActiveChannel(platform.Id) : null;

        if (!platform.UsesChatStatusForBotIndicator)
        {
            RefreshBroadcasterConfigWarning(platform, group, active);
            group.UpdateVisibility();
            return;
        }

        if (!platform.IsEnabled)
        {
            group.Bot.Reset();
            group.ResetBroadcasterMonitoring();
            group.UpdateVisibility();
            return;
        }

        if (_catalogStore is not null && platform.UsesChannelCatalog
            && active?.GetAccountAssignment(PlatformAuthRole.Broadcaster) is null)
        {
            group.ResetBroadcasterMonitoring();
        }

        var phase = _connectionController?.GetPhase(platform.Id) ?? BotLifecyclePhase.Idle;
        var chat = platform.CaptureChatStatus(phase);
        var lacksBotAuth = _authRegistry is not null
            && _authRegistry.TryGet(platform.Id, out var auth)
            && auth!.HasAuthorizationMaterial(PlatformAuthRole.Bot, active?.BotContextId) is false;

        var (text, severity, tooltip) = DescribeChatBotIndicator(platform.DisplayName, phase, chat, lacksBotAuth);
        group.Bot.ApplyCustom(text, severity, tooltip);
        group.UpdateVisibility();
    }

    private void RefreshBroadcasterConfigWarning(
        IChatPlatform platform,
        PlatformMonitoringGroupViewModel group,
        ChannelCatalogEntry? active)
    {
        if (!platform.IsEnabled || !platform.UsesChannelCatalog || _catalogStore is null)
        {
            group.ClearBroadcasterConfigWarning();
            return;
        }

        var broadcasterAssignment = active?.GetAccountAssignment(PlatformAuthRole.Broadcaster);
        if (broadcasterAssignment is null)
        {
            group.ClearBroadcasterConfigWarning();
            return;
        }

        var lacksBroadcasterAuth = _authRegistry is not null
            && _authRegistry.TryGet(platform.Id, out var auth)
            && auth!.HasAuthorizationMaterial(PlatformAuthRole.Broadcaster, broadcasterAssignment.ContextId) is false;

        if (lacksBroadcasterAuth)
        {
            group.ApplyBroadcasterConfigWarning(
                "Стример: вход",
                $"Мониторинг стрима ({platform.DisplayName}), стример: нужна авторизация стримера");
            return;
        }

        if (!broadcasterAssignment.IsVerified)
        {
            var channelName = string.IsNullOrWhiteSpace(active?.DisplayName)
                ? active?.ChannelId ?? platform.DisplayName
                : active.DisplayName;
            group.ApplyBroadcasterConfigWarning(
                "Стример: доступ",
                $"Мониторинг стрима ({platform.DisplayName}), стример: проверьте доступ аккаунта на канале «{channelName}»");
            return;
        }

        group.ClearBroadcasterConfigWarning();
    }

    private static (string Text, StatusSeverity Severity, string Tooltip) DescribeChatBotIndicator(
        string platformName,
        BotLifecyclePhase phase,
        ChatConnectionStatus? chat,
        bool lacksBotAuthorization)
    {
        if (chat?.State == ConnectionState.Connected && chat.Issue == ChatReadIssue.None)
        {
            return ("Бот", StatusSeverity.Success, $"Чат {platformName}, бот: подключён");
        }

        if (phase == BotLifecyclePhase.Disconnecting)
        {
            return ("Бот: откл…", StatusSeverity.Info, $"Чат {platformName}, бот: отключение");
        }

        if (chat?.Issue == ChatReadIssue.MissingBotAuth
            || (chat?.State != ConnectionState.Connected && lacksBotAuthorization))
        {
            return ("Бот: вход", StatusSeverity.Warning, $"Чат {platformName}, бот: нужна авторизация бота");
        }

        if (chat?.Issue == ChatReadIssue.QuotaExhausted)
        {
            return ("Бот: квота", StatusSeverity.Warning, $"Чат {platformName}, бот: исчерпана квота API");
        }

        if (chat?.Issue == ChatReadIssue.ChatDisabled)
        {
            return ("Бот: чат выкл.", StatusSeverity.None, $"Чат {platformName}, бот: чат отключён на трансляции");
        }

        if (chat?.Issue == ChatReadIssue.WaitingForActiveBroadcast)
        {
            return ("Бот: ждёт эфир", StatusSeverity.Info, $"Чат {platformName}, бот: ждёт начала эфира");
        }

        if (chat?.Issue == ChatReadIssue.TransientError || chat?.State == ConnectionState.Reconnecting)
        {
            return ("Бот: повтор", StatusSeverity.Warning, $"Чат {platformName}, бот: сбой чтения, повтор подключения");
        }

        if (phase == BotLifecyclePhase.Connecting || chat?.State == ConnectionState.Connecting)
        {
            return ("Бот: …", StatusSeverity.Info, $"Чат {platformName}, бот: подключение");
        }

        if (phase == BotLifecyclePhase.Failed || chat?.State == ConnectionState.Failed)
        {
            return ("Бот: ошибка", StatusSeverity.Error, $"Чат {platformName}, бот: ошибка подключения");
        }

        return ("Бот", StatusSeverity.None, $"Чат {platformName}, бот: отключён");
    }

    private void Apply(StreamMonitoringStatusChanged statusEvent)
    {
        if (!_groupsByPlatform.TryGetValue(statusEvent.Platform, out var group))
        {
            return;
        }

        var platform = _platformRegistry.Find(statusEvent.Platform);
        var resetOnDisconnect = statusEvent.Status == StreamMonitoringStatus.Disconnected
            && platform is { IsEnabled: false };
        var hasBroadcasterAssignment = platform is null
            || _catalogStore is null
            || !platform.UsesChannelCatalog
            || _catalogStore.GetActiveChannel(platform.Id)?.GetAccountAssignment(PlatformAuthRole.Broadcaster) is not null;

        var pollingSuffix = statusEvent.Platform == StreamingPlatform.YouTube
            ? BuildYouTubePollingTooltipSuffix()
            : null;
        group.Apply(
            statusEvent.Role,
            statusEvent.Status,
            statusEvent.Detail,
            resetOnDisconnect,
            pollingSuffix,
            hasBroadcasterAssignment);
        RefreshVisibility();
    }

    private void ApplyChannelState(ChannelMonitoringStateChanged evt)
    {
        if (!_groupsByPlatform.TryGetValue(evt.Platform, out var group))
        {
            return;
        }

        var pollingSuffix = evt.Platform == StreamingPlatform.YouTube
            ? BuildYouTubePollingTooltipSuffix()
            : null;
        group.ApplyChannelSnapshot(evt.Snapshot, pollingSuffix);
        RefreshVisibility();
    }

    private string? BuildYouTubePollingTooltipSuffix()
    {
        var monitorStatus = _youtubeMonitorDiagnostics?.CaptureDiagnostics();
        var chatStatus = _youtubeChatDiagnostics?.CaptureDiagnostics();

        var parts = new List<string>(2);
        if (monitorStatus is { Enabled: true, Transport: not YouTubeMonitoringTransport.None }
            && YouTubeQuotaStatusViewModel.FormatPollingInterval(monitorStatus.PollingInterval) is { } monitorPolling)
        {
            parts.Add(monitorPolling);
        }

        if (chatStatus is { Transport: not YouTubeChatTransport.None }
            && YouTubeQuotaStatusViewModel.FormatPollingInterval(chatStatus.PollingInterval) is { } chatPolling)
        {
            parts.Add($"чат: {char.ToLowerInvariant(chatPolling[0])}{chatPolling[1..]}");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    private void RefreshVisibility()
    {
        var visibleCount = 0;
        var hasSecondaryVisible = false;
        var primaryPlatform = Groups.Count > 0 ? Groups[0].Platform : (StreamingPlatform?)null;

        foreach (var item in Groups)
        {
            if (!item.IsVisible)
            {
                continue;
            }

            visibleCount++;

            if (Groups.Count > 1 && item.Platform != primaryPlatform)
            {
                hasSecondaryVisible = true;
            }
        }

        IsVisible = visibleCount > 0;
        ShowPlatformIcons = visibleCount > 1 || hasSecondaryVisible;
    }
}

public sealed partial class PlatformMonitoringGroupViewModel : ObservableObject
{
    private readonly Dictionary<ChannelKey, ChannelMonitoringSnapshot> _channelSnapshots = [];
    private readonly bool _singleActiveRole;
    private readonly bool _usesChatStatusForBotIndicator;
    private PlatformAuthRole? _activeMonitoringRole;
    private (string Text, string Tooltip)? _broadcasterConfigWarning;
    private bool _showingBroadcasterConfigWarning;

    [ObservableProperty]
    private bool _isVisible;

    public PlatformMonitoringGroupViewModel(
        StreamingPlatform platform,
        string displayName,
        bool singleActiveRole = false,
        bool usesChatStatusForBotIndicator = false)
    {
        Platform = platform;
        DisplayName = displayName;
        _singleActiveRole = singleActiveRole;
        _usesChatStatusForBotIndicator = usesChatStatusForBotIndicator;
    }

    public StreamingPlatform Platform { get; }

    public string DisplayName { get; }

    public StreamMonitoringIndicatorViewModel Bot { get; } = new("Бот");

    public StreamMonitoringIndicatorViewModel Broadcaster { get; } = new("Стример");

    public StreamMonitoringIndicatorViewModel Channels { get; } = new("Каналы");

    public void UpdateVisibility()
    {
        IsVisible = Bot.IsReported || Broadcaster.IsReported || Channels.IsReported;
    }

    public void ResetBroadcasterMonitoring()
    {
        Broadcaster.Reset();
        _activeMonitoringRole = null;
    }

    public void ApplyBroadcasterConfigWarning(string text, string tooltip)
    {
        _broadcasterConfigWarning = (text, tooltip);
        if (!Broadcaster.IsReported || Broadcaster.Severity == StatusSeverity.None || _showingBroadcasterConfigWarning)
        {
            Broadcaster.ApplyCustom(text, StatusSeverity.Warning, tooltip);
            _showingBroadcasterConfigWarning = true;
        }
    }

    public void ClearBroadcasterConfigWarning()
    {
        _broadcasterConfigWarning = null;
        if (_showingBroadcasterConfigWarning)
        {
            Broadcaster.Reset();
            _showingBroadcasterConfigWarning = false;
        }
    }

    public void Apply(
        PlatformAuthRole role,
        StreamMonitoringStatus status,
        string? detail,
        bool resetWhenDisconnected = false,
        string? tooltipSuffix = null,
        bool hasBroadcasterAssignment = true)
    {
        if (_usesChatStatusForBotIndicator)
        {
            if (!hasBroadcasterAssignment)
            {
                ResetBroadcasterMonitoring();
                UpdateVisibility();
                return;
            }

            if (status != StreamMonitoringStatus.Disconnected)
            {
                _activeMonitoringRole = role;
                Broadcaster.Apply(status, detail, tooltipSuffix);
            }
            else if (resetWhenDisconnected)
            {
                ResetBroadcasterMonitoring();
            }
            else if (_activeMonitoringRole is null || _activeMonitoringRole == role)
            {
                Broadcaster.Apply(status, detail, tooltipSuffix);
            }

            UpdateVisibility();
            return;
        }

        var indicator = role switch
        {
            PlatformAuthRole.Broadcaster => Broadcaster,
            _ => Bot,
        };

        if (role == PlatformAuthRole.Broadcaster && status != StreamMonitoringStatus.Disconnected)
        {
            _showingBroadcasterConfigWarning = false;
        }

        var other = role == PlatformAuthRole.Broadcaster ? Bot : Broadcaster;
        var suppressSupersededDisconnect = _singleActiveRole
            && status == StreamMonitoringStatus.Disconnected
            && other.IsReported
            && other.Severity != StatusSeverity.None;

        if ((resetWhenDisconnected || suppressSupersededDisconnect) && status == StreamMonitoringStatus.Disconnected)
        {
            if (role == PlatformAuthRole.Broadcaster && !resetWhenDisconnected && _broadcasterConfigWarning is { } warning)
            {
                Broadcaster.ApplyCustom(warning.Text, StatusSeverity.Warning, warning.Tooltip);
                _showingBroadcasterConfigWarning = true;
            }
            else
            {
                if (role == PlatformAuthRole.Broadcaster)
                {
                    _showingBroadcasterConfigWarning = false;
                }

                indicator.Reset();
            }
        }
        else if (role == PlatformAuthRole.Broadcaster
                 && status == StreamMonitoringStatus.Disconnected
                 && _broadcasterConfigWarning is { } configWarning)
        {
            Broadcaster.ApplyCustom(configWarning.Text, StatusSeverity.Warning, configWarning.Tooltip);
            _showingBroadcasterConfigWarning = true;
        }
        else
        {
            indicator.Apply(status, detail, tooltipSuffix);
            if (_singleActiveRole
                && status != StreamMonitoringStatus.Disconnected
                && !HasUnhealthySeverity(other))
            {
                other.Reset();
            }
        }

        UpdateVisibility();
    }

    private static bool HasUnhealthySeverity(StreamMonitoringIndicatorViewModel indicator) =>
        indicator.IsReported && indicator.Severity is StatusSeverity.Warning or StatusSeverity.Error;

    public void ApplyChannelSnapshot(ChannelMonitoringSnapshot snapshot, string? tooltipSuffix = null)
    {
        if (snapshot.Availability == ChannelMonitoringAvailability.Disabled)
        {
            _channelSnapshots.Remove(snapshot.Channel);
        }
        else
        {
            _channelSnapshots[snapshot.Channel] = snapshot;
        }

        if (_channelSnapshots.Count == 0)
        {
            Channels.Reset();
            IsVisible = Bot.IsReported || Broadcaster.IsReported;
            return;
        }

        var unavailable = _channelSnapshots.Values
            .Where(static s => s.Availability == ChannelMonitoringAvailability.Unavailable)
            .ToArray();
        var degraded = _channelSnapshots.Values
            .Where(static s => s.Availability == ChannelMonitoringAvailability.Degraded)
            .ToArray();

        if (unavailable.Length > 0)
        {
            var details = string.Join("; ", unavailable.Select(FormatSnapshotIssue));
            Channels.ApplyCustom($"Каналы: недоступно ({unavailable.Length})", StatusSeverity.Error, AppendSuffix(details, tooltipSuffix));
        }
        else if (degraded.Length > 0)
        {
            var details = string.Join("; ", degraded.Select(FormatSnapshotIssue));
            Channels.ApplyCustom($"Каналы: ограничено ({degraded.Length})", StatusSeverity.Warning, AppendSuffix(details, tooltipSuffix));
        }
        else if (_channelSnapshots.Count > 1)
        {
            var names = string.Join(", ", _channelSnapshots.Values.Select(static s => s.ChannelDisplayName));
            Channels.ApplyCustom($"Каналы: {_channelSnapshots.Count}", StatusSeverity.Success, AppendSuffix($"Фоновый мониторинг: {names}", tooltipSuffix));
        }
        else
        {
            Channels.Reset();
        }

        UpdateVisibility();
    }

    private static string AppendSuffix(string text, string? suffix) =>
        string.IsNullOrWhiteSpace(suffix) ? text : $"{text} – {suffix}";

    private static string FormatSnapshotIssue(ChannelMonitoringSnapshot snapshot)
    {
        return string.IsNullOrWhiteSpace(snapshot.Detail)
            ? snapshot.ChannelDisplayName
            : $"{snapshot.ChannelDisplayName}: {snapshot.Detail}";
    }
}

public sealed partial class StreamMonitoringIndicatorViewModel : ObservableObject
{
    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private StatusSeverity _severity;

    [ObservableProperty]
    private string _tooltip = string.Empty;

    [ObservableProperty]
    private bool _isReported;

    public StreamMonitoringIndicatorViewModel(string role)
    {
        Role = role;
        _text = role;
    }

    public string Role { get; }

    public void Apply(StreamMonitoringStatus status, string? detail, string? tooltipSuffix = null)
    {
        IsReported = true;

        var (shortText, tooltipLabel, severity) = status switch
        {
            StreamMonitoringStatus.Connecting => ($"{Role}: …", "подключение", StatusSeverity.Info),
            StreamMonitoringStatus.Connected => (Role, "подключён", StatusSeverity.Success),
            StreamMonitoringStatus.Reconnecting => ($"{Role}: повтор", "переподключение", StatusSeverity.Warning),
            StreamMonitoringStatus.Failed => ($"{Role}: ошибка", "ошибка", StatusSeverity.Error),
            _ => (Role, "остановлен", StatusSeverity.None),
        };

        Text = shortText;
        Severity = severity;
        var baseTooltip = string.IsNullOrWhiteSpace(detail)
            ? $"Мониторинг стрима, {Role.ToLowerInvariant()}: {tooltipLabel}"
            : $"Мониторинг стрима, {Role.ToLowerInvariant()}: {tooltipLabel} ({detail})";
        Tooltip = string.IsNullOrWhiteSpace(tooltipSuffix)
            ? baseTooltip
            : $"{baseTooltip} – {tooltipSuffix}";
    }

    public void ApplyCustom(string text, StatusSeverity severity, string tooltip)
    {
        IsReported = true;
        Text = text;
        Severity = severity;
        Tooltip = tooltip;
    }

    public void Reset()
    {
        IsReported = false;
        Text = Role;
        Severity = StatusSeverity.None;
        Tooltip = string.Empty;
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services.Platform;
using MahApps.Metro.IconPacks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Chat.History;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Settings;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Server.Images;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Helix;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel : DashboardTileViewModel, IUserLinkSource, IDisposable
{
    public const string TileTypeId = "multiplatform-chat";
    public const int MaxFeedItems = 250;
    public const double DefaultFeedFontSize = 13.0;
    public const double MinFeedFontSize = 11.0;
    public const double MaxFeedFontSize = 24.0;
    public const double FontSizeStep = 1.0;

    private readonly ChatHistoryManager _chatHistory;
    private readonly IChatHistorySettingsProvider? _chatSettingsProvider;
    private readonly IChatPlatformRegistry? _platformRegistry;
    private readonly IUiDispatcher? _uiDispatcher;
    private readonly ISettingsStore? _uiSettings;
    private readonly BroadcastHistoryStore? _broadcastHistoryStore;
    private readonly ChatMessageImageProvider? _imageProvider;
    private readonly IBotConnectionController? _connectionController;
    private readonly IPlatformAuthRegistry? _authRegistry;
    private readonly ChannelCatalogStore? _channelCatalog;
    private readonly IReadOnlyList<IPlatformEnablementSource> _enablementSources;
    private readonly IClipboardService? _clipboard;
    private readonly IShellLauncher? _shellLauncher;
    private readonly IDialogService? _dialogService;
    private readonly ITwitchHelixClient? _twitchHelix;
    private readonly ILogger<MultiplatformChatTileViewModel>? _logger;
    private readonly IReadOnlyList<IPlatformAccountDirectory> _accountDirectories;
    private readonly ChatModerationRequests? _moderation;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<ChatFeedItemViewModel> _allItems = [];
    private readonly ChatFeedHistoryBoundaryItemViewModel _historyBoundaryItem = new();
    private readonly Dictionary<string, ChatFeedStreamDividerItemViewModel> _streamDividers = new(StringComparer.Ordinal);
    private IReadOnlyList<BroadcastRecord> _knownBroadcasts = [];
    private ObsChatSettings? _obsChatSettings;

    private double _feedFontSize;
    private bool _suppressPersist;

    [ObservableProperty]
    private PlatformFilterOption _selectedPlatformFilter = PlatformFilterOption.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    private bool _isPinnedToBottom = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread), nameof(UnreadButtonText))]
    private int _unreadCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FeedLineHeight), nameof(FeedItemPadding))]
    private bool _isCompactMode;

    [ObservableProperty]
    private bool _showTimestamps;

    [ObservableProperty]
    private bool _showPlatformIcons;

    [ObservableProperty]
    private bool _showRoleBadges;

    [ObservableProperty]
    private bool _isAppearancePanelOpen;

    [ObservableProperty]
    private IReadOnlyList<ChatSourceStatus> _sourceStatuses = [];

    public MultiplatformChatTileViewModel(
        ChatHistoryManager chatHistory,
        IEventBus eventBus,
        IChatHistorySettingsProvider? chatSettingsProvider = null,
        IUiDispatcher? uiDispatcher = null,
        IChatPlatformRegistry? platformRegistry = null,
        ISettingsStore? uiSettings = null,
        BroadcastHistoryStore? broadcastHistoryStore = null,
        ObsChatStore? obsChatStore = null,
        ChatMessageImageProvider? imageProvider = null,
        IBotConnectionController? connectionController = null,
        IPlatformAuthRegistry? authRegistry = null,
        ChannelCatalogStore? channelCatalog = null,
        IEnumerable<IPlatformEnablementSource>? enablementSources = null,
        IClipboardService? clipboard = null,
        IShellLauncher? shellLauncher = null,
        IDialogService? dialogService = null,
        [FromKeyedServices(TwitchEndpoints.HelixBotClient)] ITwitchHelixClient? twitchHelix = null,
        ILogger<MultiplatformChatTileViewModel>? logger = null,
        IEnumerable<IPlatformAccountDirectory>? accountDirectories = null,
        ChatModerationRequests? moderation = null,
        PollsTileViewModel? pollsTile = null)
        : base(TileTypeId, "Общий чат", minWidth: 280, minHeight: 220)
    {
        ArgumentNullException.ThrowIfNull(chatHistory);
        ArgumentNullException.ThrowIfNull(eventBus);

        _chatHistory = chatHistory;
        _chatSettingsProvider = chatSettingsProvider;
        _platformRegistry = platformRegistry;
        _uiDispatcher = uiDispatcher;
        _uiSettings = uiSettings;
        _broadcastHistoryStore = broadcastHistoryStore;
        _imageProvider = imageProvider;
        _connectionController = connectionController;
        _authRegistry = authRegistry;
        _channelCatalog = channelCatalog;
        _enablementSources = enablementSources?.ToArray() ?? [];
        _clipboard = clipboard;
        _shellLauncher = shellLauncher;
        _dialogService = dialogService;
        _twitchHelix = twitchHelix;
        _logger = logger;
        _accountDirectories = accountDirectories?.ToArray() ?? [];
        _moderation = moderation;
        _pollsTile = pollsTile;
        _obsChatSettings = obsChatStore?.Load();
        PlatformOptions = PlatformFilterOption.ForRegistry(platformRegistry);

        _feedFontSize = LoadFontSize();
        _isCompactMode = LoadBool(SettingsKeys.ChatFeedCompactMode, defaultValue: false);
        _showTimestamps = LoadBool(SettingsKeys.ChatFeedShowTimestamps, defaultValue: true);
        _showPlatformIcons = LoadBool(SettingsKeys.ChatFeedShowPlatformIcons, defaultValue: true);
        _showRoleBadges = LoadBool(SettingsKeys.ChatFeedShowRoleBadges, defaultValue: true);
        _animateEmotes = LoadBool(SettingsKeys.ChatFeedAnimateEmotes, defaultValue: true);

        HeaderActions.Add(new ToolbarItemViewModel(
            PackIconLucideKind.ALargeSmall,
            ToggleAppearancePanelCommand,
            "Шрифт и настройки отображения ленты"));
        HeaderActions.Add(new ToolbarItemViewModel(
            PackIconLucideKind.Search,
            ToggleSearchPanelCommand,
            "Поиск в истории чата"));
        HeaderActions.Add(new ToolbarItemViewModel(
            PackIconLucideKind.MessageSquarePlus,
            ToggleComposerCommand,
            "Написать в чат"));

        _subscriptions.Add(eventBus.SubscribeOnUi<ChatHistoryLoaded>(OnChatHistoryLoaded));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatMessageReceived>(OnChatMessageReceived));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatMessagesDeleted>(OnChatMessagesDeleted));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatHistoryCleared>(OnChatHistoryCleared));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatReadingGapDetected>(OnChatReadingGapDetected));
        _subscriptions.Add(eventBus.SubscribeOnUi<ActiveChannelChanged>(OnActiveChannelChanged));
        _subscriptions.Add(eventBus.SubscribeOnUi<YouTubeActiveBroadcastChanged>(_ =>
        {
            RefreshSourceStatuses();
            OnStreamContextChanged();
        }));
        _subscriptions.Add(eventBus.SubscribeOnUi<StreamWentOnline>(_ =>
        {
            RefreshSourceStatuses();
            OnStreamContextChanged();
        }));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatSettingsChangedEvent>(OnObsChatSettingsChanged));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformConnectionChanged>(_ => RefreshSourceStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformChatStatusChanged>(_ => RefreshSourceStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformChatAvailabilityChanged>(_ => RefreshSourceStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<PlatformAuthorizationRefreshed>(_ => RefreshSourceStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatIngestionStarted>(_ => RefreshSourceStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<ChatIngestionStopped>(_ => RefreshSourceStatuses()));
        _subscriptions.Add(eventBus.SubscribeOnUi<StreamMonitoringStatusChanged>(status =>
        {
            if (status.Platform == StreamingPlatform.Twitch && status.Role == PlatformAuthRole.Bot)
            {
                RefreshSourceStatuses();
            }
        }));

        foreach (var source in _enablementSources)
        {
            source.Changed += OnPlatformEnablementChanged;
        }

        if (_channelCatalog is not null)
        {
            _channelCatalog.Changed += OnChannelCatalogChanged;
        }

        if (_chatSettingsProvider is not null)
        {
            _chatSettingsProvider.Changed += OnChatSettingsChanged;
        }

        LoadInitialHistory();
        RefreshSourceStatuses();
    }

    public event EventHandler<PlatformUserKey>? UserRequested;

    public event EventHandler? ScrollToBottomRequested;

    public event EventHandler? FeedRefreshed;

    public event EventHandler<StreamingPlatform>? ConnectionRequested;

    public event EventHandler<StreamingPlatform>? PlatformSetupRequested;

    public override PackIconLucideKind Icon => PackIconLucideKind.MessagesSquare;

    public override bool FillsAvailableSpace => true;

    public override bool GrowsWithSpace => true;

    public IReadOnlyList<PlatformFilterOption> PlatformOptions { get; }

    public ObservableCollection<ChatFeedItemViewModel> Items { get; } = [];

    public bool IsEmpty => Items.Count == 0;

    public bool HasUnread => UnreadCount > 0 && !IsPinnedToBottom;

    public string UnreadButtonText => $"↓ Новые сообщения ({UnreadCount})";

    public double FeedFontSize
    {
        get => _feedFontSize;
        set
        {
            var normalized = ClampFontSize(value);
            if (!SetProperty(ref _feedFontSize, normalized))
            {
                return;
            }

            NotifyFontMetricsChanged();
            IncreaseFontSizeCommand.NotifyCanExecuteChanged();
            DecreaseFontSizeCommand.NotifyCanExecuteChanged();
            PersistSetting(SettingsKeys.ChatFeedFontSize, normalized.ToString("0.##", CultureInfo.InvariantCulture));
        }
    }

    public double FeedMetaFontSize => Math.Max(10.0, FeedFontSize - 2.0);

    public double FeedLineHeight => IsCompactMode
        ? Math.Round(FeedFontSize * 1.28)
        : Math.Round(FeedFontSize * 1.48);

    public Thickness FeedItemPadding => IsCompactMode
        ? new Thickness(2, 1, 2, 1)
        : new Thickness(2, 3, 2, 3);

    public double FeedPlatformIconSize => Math.Round(FeedFontSize * 1.05);

    public string FeedFontSizeText => string.Create(CultureInfo.InvariantCulture, $"{FeedFontSize:0} px");

    public bool CanDecreaseFontSize => FeedFontSize > MinFeedFontSize;

    public bool CanIncreaseFontSize => FeedFontSize < MaxFeedFontSize;

    public void UpdateScrollPosition(bool isAtBottom)
    {
        IsPinnedToBottom = isAtBottom;

        if (isAtBottom && UnreadCount != 0)
        {
            UnreadCount = 0;
        }
    }

    [RelayCommand]
    private void ScrollToBottom()
    {
        IsPinnedToBottom = true;
        UnreadCount = 0;
        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanIncreaseFontSize))]
    private void IncreaseFontSize()
    {
        FeedFontSize = Math.Min(MaxFeedFontSize, FeedFontSize + FontSizeStep);
    }

    [RelayCommand(CanExecute = nameof(CanDecreaseFontSize))]
    private void DecreaseFontSize()
    {
        FeedFontSize = Math.Max(MinFeedFontSize, FeedFontSize - FontSizeStep);
    }

    [RelayCommand]
    private void ToggleAppearancePanel()
    {
        IsAppearancePanelOpen = !IsAppearancePanelOpen;
    }

    [RelayCommand]
    private void ResetAppearance()
    {
        _suppressPersist = true;
        try
        {
            FeedFontSize = DefaultFeedFontSize;
            IsCompactMode = false;
            ShowTimestamps = true;
            ShowPlatformIcons = true;
            ShowRoleBadges = true;
            AnimateEmotes = true;
        }
        finally
        {
            _suppressPersist = false;
        }

        PersistAllAppearanceSettings();
    }

    public void Dispose()
    {
        if (_channelCatalog is not null)
        {
            _channelCatalog.Changed -= OnChannelCatalogChanged;
        }

        foreach (var source in _enablementSources)
        {
            source.Changed -= OnPlatformEnablementChanged;
        }

        if (_chatSettingsProvider is not null)
        {
            _chatSettingsProvider.Changed -= OnChatSettingsChanged;
        }

        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
    }

    partial void OnSelectedPlatformFilterChanged(PlatformFilterOption value)
    {
        RebuildVisibleItems();
        RefreshSourceStatuses();
        ScrollToBottom();
    }

    partial void OnIsCompactModeChanged(bool value)
    {
        PersistBool(SettingsKeys.ChatFeedCompactMode, value);
    }

    partial void OnShowTimestampsChanged(bool value)
    {
        PersistBool(SettingsKeys.ChatFeedShowTimestamps, value);
    }

    partial void OnShowPlatformIconsChanged(bool value)
    {
        PersistBool(SettingsKeys.ChatFeedShowPlatformIcons, value);
    }

    partial void OnShowRoleBadgesChanged(bool value)
    {
        PersistBool(SettingsKeys.ChatFeedShowRoleBadges, value);
    }

    private double LoadFontSize()
    {
        var raw = _uiSettings?.GetStringValue(SettingsKeys.ChatFeedFontSize);
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return ClampFontSize(parsed);
        }

        return DefaultFeedFontSize;
    }

    private bool LoadBool(string key, bool defaultValue)
    {
        var raw = _uiSettings?.GetStringValue(key);
        return bool.TryParse(raw, out var parsed) ? parsed : defaultValue;
    }

    private void PersistBool(string key, bool value)
    {
        PersistSetting(key, value ? "true" : "false");
    }

    private void PersistSetting(string key, string value)
    {
        if (_suppressPersist)
        {
            return;
        }

        _uiSettings?.SetValue(key, value);
    }

    private void PersistAllAppearanceSettings()
    {
        PersistSetting(SettingsKeys.ChatFeedFontSize, FeedFontSize.ToString("0.##", CultureInfo.InvariantCulture));
        PersistBool(SettingsKeys.ChatFeedCompactMode, IsCompactMode);
        PersistBool(SettingsKeys.ChatFeedShowTimestamps, ShowTimestamps);
        PersistBool(SettingsKeys.ChatFeedShowPlatformIcons, ShowPlatformIcons);
        PersistBool(SettingsKeys.ChatFeedShowRoleBadges, ShowRoleBadges);
        PersistBool(SettingsKeys.ChatFeedAnimateEmotes, AnimateEmotes);
    }

    private void NotifyFontMetricsChanged()
    {
        OnPropertyChanged(nameof(FeedMetaFontSize));
        OnPropertyChanged(nameof(FeedLineHeight));
        OnPropertyChanged(nameof(FeedPlatformIconSize));
        OnPropertyChanged(nameof(FeedFontSizeText));
        OnPropertyChanged(nameof(CanDecreaseFontSize));
        OnPropertyChanged(nameof(CanIncreaseFontSize));
    }

    private static double ClampFontSize(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, MinFeedFontSize, MaxFeedFontSize)
            : DefaultFeedFontSize;

    private void OnChatSettingsChanged(Core.Settings.Chat.ChatSettings _)
    {
        void Reload()
        {
            LoadInitialHistory();
            if (IsPinnedToBottom)
            {
                ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        if (_uiDispatcher is not null)
        {
            _uiDispatcher.Invoke(Reload);
        }
        else
        {
            Reload();
        }
    }

    private void OnObsChatSettingsChanged(ChatSettingsChangedEvent @event)
    {
        void Apply()
        {
            _obsChatSettings = @event.Settings;
            RefreshMessageImages();
        }

        if (_uiDispatcher is not null)
        {
            _uiDispatcher.Invoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    private void LoadInitialHistory()
    {
        _allItems.RemoveAll(static item => item is not ChatFeedGapItemViewModel);
        RefreshKnownStreamSessions();

        var showHistory = _chatSettingsProvider?.GetCurrent().ShowHistoryInApp ?? false;
        var history = showHistory ? _chatHistory.GetActiveChannelHistory() : _chatHistory.GetActiveHistory();

        foreach (var entry in history.Where(entry => (!entry.IsHistorical || showHistory) && ShouldDisplayEntry(entry))
            .GroupBy(static entry => entry.Platform)
            .SelectMany(static entries => entries.TakeLast(MaxFeedItems))
            .OrderBy(static entry => entry.Timestamp.ToUniversalTime()))
        {
            _allItems.Add(CreateMessageItem(entry));
        }

        SortMessagesChronologically();
        RebuildVisibleItems();
        UnreadCount = 0;
    }

    private void OnStreamContextChanged()
    {
        RefreshKnownStreamSessions();
        RebuildVisibleItems();
    }

    private void RefreshKnownStreamSessions()
    {
        if (_broadcastHistoryStore is null)
        {
            _knownBroadcasts = [];
            return;
        }

        try
        {
            _knownBroadcasts = _broadcastHistoryStore.LoadVisible().Broadcasts
                .Where(static broadcast => !broadcast.IsHidden)
                .OrderBy(static broadcast => broadcast.StartedAt)
                .ToArray();
        }
        catch
        {
            _knownBroadcasts = [];
        }
    }

    private void OnChatHistoryLoaded(ChatHistoryLoaded historyEvent)
    {
        var showHistory = _chatSettingsProvider?.GetCurrent().ShowHistoryInApp ?? false;
        var scopeMatches = showHistory
            ? _chatHistory.IsActiveChannel(historyEvent.Scope.Platform, historyEvent.Scope.ChannelId)
            : _chatHistory.IsActiveScope(historyEvent.Scope);

        if (!scopeMatches)
        {
            return;
        }

        var addedAny = false;

        foreach (var entry in historyEvent.AddedEntries)
        {
            if ((entry.IsHistorical && !showHistory) || !ShouldDisplayEntry(entry))
            {
                continue;
            }

            if (UpsertMessage(entry))
            {
                addedAny = true;
            }
        }

        if (!addedAny)
        {
            return;
        }

        SortMessagesChronologically();
        TrimPlatformItems();
        RebuildVisibleItems();

        if (IsPinnedToBottom)
        {
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnActiveChannelChanged(ActiveChannelChanged changed)
    {
        if (OpenThread?.Platform == changed.Platform)
        {
            OpenThread = null;
        }

        _allItems.RemoveAll(item => item is ChatFeedGapItemViewModel gap && gap.Platform == changed.Platform);
        LoadInitialHistory();
        RefreshSourceStatuses();

        if (IsPinnedToBottom)
        {
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnChannelCatalogChanged(object? sender, EventArgs e) => OnPlatformEnablementChanged();

    private void OnPlatformEnablementChanged()
    {
        if (_uiDispatcher is not null)
        {
            _uiDispatcher.Invoke(RefreshSourceStatuses);
        }
        else
        {
            RefreshSourceStatuses();
        }
    }

    private void RefreshSourceStatuses()
    {
        var statuses = _platformRegistry?.All.Select(DescribeSource).ToArray() ?? [];
        if (!SourceStatuses.SequenceEqual(statuses))
        {
            SourceStatuses = statuses;
        }

        if (IsComposerOpen)
        {
            RefreshComposeTargets();
        }
    }

    private ChatSourceStatus DescribeSource(IChatPlatform platform)
    {
        var phase = _connectionController?.GetPhase(platform.Id) ?? BotLifecyclePhase.Idle;
        var connection = platform.CaptureChatStatus(phase);
        var state = connection?.State ?? ConnectionState.Disconnected;
        var issue = connection?.Issue ?? ChatReadIssue.None;
        var channel = _channelCatalog?.GetActiveChannel(platform.Id);
        var needsAuthorization = state != ConnectionState.Connected && _authRegistry?.TryGet(platform.Id, out var auth) == true
            && auth!.HasAuthorizationMaterial(PlatformAuthRole.Bot, channel?.BotContextId) is false;

        var (label, action, connect) = (platform.IsEnabled, phase, issue, state) switch
        {
            (false, _, _, _) => ("Площадка выключена", "Настроить площадку", false),
            (_, BotLifecyclePhase.Disconnecting, _, _) => ("Отключение…", null, false),
            (_, _, ChatReadIssue.MissingBotAuth, _) => ("Нужен вход", "Настроить вход", false),
            (_, _, ChatReadIssue.QuotaExhausted, _) => ("Квота исчерпана", "Открыть настройки канала", false),
            (_, _, ChatReadIssue.ChatDisabled, _) => ("Чат выключен на эфире", "Открыть настройки канала", false),
            (_, _, ChatReadIssue.WaitingForActiveBroadcast, _) => ("Ожидание эфира", "Открыть настройки канала", false),
            (_, _, ChatReadIssue.TransientError, _) or (_, _, _, ConnectionState.Reconnecting) => ("Восстанавливается связь…", null, false),
            (_, _, ChatReadIssue.SubscriptionFailed, _) => ("Не удалось начать чтение", "Проверить настройки", false),
            (_, _, _, ConnectionState.Connected) => ("Подключён", null, false),
            (_, _, _, ConnectionState.Connecting) => ("Подключение…", null, false),
            _ when needsAuthorization => ("Нужен вход", "Настроить вход", false),
            (_, BotLifecyclePhase.Failed, _, _) => ("Не удалось подключиться", "Повторить подключение", true),
            (_, _, _, ConnectionState.Failed) => ("Не удалось подключиться", "Проверить настройки", false),
            _ => ("Отключён", "Подключить", true),
        };

        if (SelectedPlatformFilter?.Platform is { } filter && filter != platform.Id)
        {
            action = null;
        }

        return new(platform.Id, platform.DisplayName, label, action, connect);
    }

    [RelayCommand]
    private void UseSourceAction(ChatSourceStatus? status)
    {
        if (status?.ActionLabel is null || _platformRegistry?.Find(status.Platform) is not { } platform
            || DescribeSource(platform) != status)
        {
            return;
        }

        if (status.Connect)
        {
            ConnectionRequested?.Invoke(this, status.Platform);
        }
        else
        {
            PlatformSetupRequested?.Invoke(this, status.Platform);
        }
    }

    private void OnChatMessageReceived(ChatMessageReceived messageEvent)
    {
        var entry = messageEvent.HistoryEntry;
        var incomingScope = ChatHistoryScope.FromMessage(entry, messageEvent.Channel);
        if (!_chatHistory.IsActiveChannel(incomingScope.Platform, incomingScope.ChannelId)
            || !ShouldDisplayEntry(entry, messageEvent.CommandResponse))
        {
            return;
        }
        var key = ChatFeedMessageItemViewModel.CreateKey(entry);
        var existing = FindMessageByKey(key);

        if (existing is not null)
        {
            var wasVisible = HasActiveSearch && Items.Contains(existing);
            UpdateMessageItem(existing, entry);

            if (HasActiveSearch && (wasVisible || MatchesCurrentSearch(entry)))
            {
                RebuildVisibleItems();
            }

            return;
        }

        var item = CreateMessageItem(entry);
        InsertLiveMessage(item);
        TrimPlatformItems();
        if (HasActiveSearch && !MatchesCurrentSearch(entry))
        {
            return;
        }

        RebuildVisibleItems();

        if (Items.Contains(item))
        {
            if (IsPinnedToBottom)
            {
                ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                UnreadCount++;
            }
        }
    }

    private void OnChatMessagesDeleted(ChatMessagesDeleted deletedEvent)
    {
        var deletedIds = deletedEvent.DeletedMessageIds.Count > 0
            ? new HashSet<string>(deletedEvent.DeletedMessageIds, StringComparer.Ordinal)
            : null;
        var cutoffUtc = deletedEvent.CutoffUtc?.UtcDateTime;
        var removed = false;

        for (var i = _allItems.Count - 1; i >= 0; i--)
        {
            if (_allItems[i] is not ChatFeedMessageItemViewModel msg || !ScopeMatchesMessage(deletedEvent.Scope, msg))
            {
                continue;
            }

            var matchById = deletedIds is not null && deletedIds.Contains(msg.Key.MessageId);
            var matchByUser = !string.IsNullOrEmpty(deletedEvent.ModeratedUserId)
                && string.Equals(msg.UserId, deletedEvent.ModeratedUserId, StringComparison.Ordinal)
                && (cutoffUtc is null || msg.TimestampUtc <= cutoffUtc.Value);

            var clearedByTime = deletedEvent.ClearScope && cutoffUtc is { } clearedThrough && msg.TimestampUtc <= clearedThrough;
            if (matchById || matchByUser || clearedByTime)
            {
                _allItems.RemoveAt(i);
                removed = true;
            }
        }

        if (!removed && !HasActiveSearch)
        {
            return;
        }

        RebuildVisibleItems();
    }

    private void OnChatHistoryCleared(ChatHistoryCleared clearedEvent)
    {
        var cutoffUtc = (clearedEvent.ClearedAtUtc ?? DateTimeOffset.UtcNow).UtcDateTime;
        var channelFilter = string.IsNullOrWhiteSpace(clearedEvent.Channel) ? null : clearedEvent.Channel.Trim();
        var removed = false;

        for (var i = _allItems.Count - 1; i >= 0; i--)
        {
            if (ShouldClearItem(_allItems[i], clearedEvent.Platform, channelFilter, cutoffUtc))
            {
                _allItems.RemoveAt(i);
                removed = true;
            }
        }

        if (!removed && !HasActiveSearch)
        {
            return;
        }

        RebuildVisibleItems();

        if (Items.Count == 0)
        {
            UnreadCount = 0;
        }
    }

    private void OnChatReadingGapDetected(ChatReadingGapDetected gapEvent)
    {
        if (!_chatHistory.IsActiveChannel(gapEvent.Platform, gapEvent.ChannelId)
            || _allItems.LastOrDefault(item => item.PlatformFilterKey == gapEvent.Platform) is ChatFeedGapItemViewModel lastGap
                && string.Equals(lastGap.LiveChatId, gapEvent.LiveChatId, StringComparison.Ordinal)
                && string.Equals(lastGap.ChannelId, gapEvent.ChannelId, StringComparison.Ordinal))
        {
            return;
        }

        var gapItem = new ChatFeedGapItemViewModel(
            gapEvent.Platform,
            gapEvent.Channel,
            gapEvent.LiveChatId,
            gapEvent.DetectedAtUtc,
            PlatformVisuals.GetDisplayName(gapEvent.Platform, _platformRegistry),
            gapEvent.ChannelId);
        _allItems.Add(gapItem);
        SortMessagesChronologically();
        TrimPlatformItems();
        RebuildVisibleItems();

        if (Items.Contains(gapItem) && IsPinnedToBottom)
        {
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private ChatFeedMessageItemViewModel CreateMessageItem(ChatMessageData entry)
    {
        var item = new ChatFeedMessageItemViewModel(
            ChatFeedMessageItemViewModel.CreateKey(entry),
            entry.Channel,
            entry.Timestamp.Kind == DateTimeKind.Utc ? entry.Timestamp : entry.Timestamp.ToUniversalTime(),
            entry.DisplayName,
            entry.Message,
            entry.UserId,
            entry.Status,
            entry.IsHistorical,
            entry.IsBot,
            entry.IsFirstTime,
            entry.Color,
            key => UserRequested?.Invoke(this, key),
            PlatformVisuals.GetDisplayName(entry.Platform, _platformRegistry),
            entry.ChatSessionId,
            entry.BroadcastId,
            entry.StreamId,
            entry.StreamStartedAtUtc,
            entry.StreamTitle,
            entry.MessageType);

        UpdateMessageItem(item, entry);
        return item;
    }

    private void RefreshMessageImages()
    {
        foreach (var item in _allItems)
        {
            if (item is ChatFeedMessageItemViewModel messageItem)
            {
                ApplyMessageImage(messageItem);
            }
        }
    }

    private void ApplyMessageImage(ChatFeedMessageItemViewModel item)
    {
        if (_imageProvider is null
            || _obsChatSettings is null
            || !MessageImagePolicy.TryBuildImageLink(
                item.MessageType,
                item.Status,
                item.IsBot,
                item.MessageText,
                _obsChatSettings,
                out var link))
        {
            item.ImageHandle = ChatMessageImageHandle.None;
            item.ImageMaxHeight = 0;
            return;
        }

        item.ImageMaxHeight = _obsChatSettings.MessageImageMaxHeightPixels;
        item.ImageHandle = _imageProvider.Request(link.Uri, _obsChatSettings.MessageImageMaxHeightPixels, _obsChatSettings);
    }

    private bool ShouldDisplayEntry(ChatMessageData entry, CommandResponseMark? responseOverride = null)
    {
        var mark = responseOverride ?? entry.CommandResponse;
        if (mark is null)
        {
            return true;
        }

        var capabilities = _platformRegistry is not null && _platformRegistry.TryGet(entry.Platform, out var platform)
            ? platform.Capabilities
            : (entry.Platform == StreamingPlatform.Twitch ? PlatformCapabilities.Whisper : PlatformCapabilities.None);

        return CommandResponseRouting.WillDeliverToChat(mark.Target, capabilities);
    }

    private ChatFeedMessageItemViewModel? FindMessageByKey(ChatFeedMessageKey key)
    {
        foreach (var item in _allItems)
        {
            if (item is ChatFeedMessageItemViewModel msg && msg.Key == key)
            {
                return msg;
            }
        }

        return null;
    }

    private bool UpsertMessage(ChatMessageData entry)
    {
        var key = ChatFeedMessageItemViewModel.CreateKey(entry);
        if (FindMessageByKey(key) is { } existing)
        {
            UpdateMessageItem(existing, entry);
            return false;
        }

        _allItems.Add(CreateMessageItem(entry));
        return true;
    }

    private void InsertLiveMessage(ChatFeedMessageItemViewModel item)
    {
        for (var i = _allItems.Count - 1; i >= 0; i--)
        {
            if (_allItems[i] is ChatFeedMessageItemViewModel existing && existing.TimestampUtc <= item.TimestampUtc)
            {
                _allItems.Insert(i + 1, item);
                return;
            }

            if (_allItems[i] is ChatFeedGapItemViewModel gap && gap.DetectedAtUtc.UtcDateTime <= item.TimestampUtc)
            {
                _allItems.Insert(i + 1, item);
                return;
            }
        }

        _allItems.Insert(0, item);
    }

    private void SortMessagesChronologically()
    {
        _allItems.Sort(static (left, right) => GetOrderTicks(left).CompareTo(GetOrderTicks(right)));
    }

    private static long GetOrderTicks(ChatFeedItemViewModel item) => item switch
    {
        ChatFeedMessageItemViewModel msg => msg.TimestampUtc.Ticks,
        ChatFeedGapItemViewModel gap => gap.DetectedAtUtc.UtcDateTime.Ticks,
        _ => long.MaxValue,
    };

    private void TrimPlatformItems()
    {
        var counts = new Dictionary<(StreamingPlatform? Platform, bool IsMessage), int>();
        for (var i = _allItems.Count - 1; i >= 0; i--)
        {
            var item = _allItems[i];
            var key = (item.PlatformFilterKey, item is ChatFeedMessageItemViewModel);
            if (counts.GetValueOrDefault(key) >= MaxFeedItems)
            {
                _allItems.RemoveAt(i);
            }
            else
            {
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
    }

    private void RebuildVisibleItems()
    {
        var filter = SelectedPlatformFilter?.Platform;
        var items = HasActiveSearch ? FindSearchResults() : _allItems;
        var filtered = new List<ChatFeedItemViewModel>(Math.Min(MaxFeedItems, items.Count));
        var remainingMessages = MaxFeedItems;

        for (var i = items.Count - 1; i >= 0; i--)
        {
            var item = items[i];
            if (filter is not null && item.PlatformFilterKey != filter)
            {
                continue;
            }

            if (item is ChatFeedMessageItemViewModel && --remainingMessages < 0)
            {
                break;
            }

            filtered.Add(item);
        }

        filtered.Reverse();
        var lastHistoricalIndex = filtered.FindLastIndex(static item => item is ChatFeedMessageItemViewModel { IsHistorical: true });
        if (lastHistoricalIndex >= 0)
        {
            filtered.Insert(lastHistoricalIndex + 1, _historyBoundaryItem);
        }

        var target = BuildItemsWithStreamDividers(filtered);
        SyncVisibleItems(target);
        OnPropertyChanged(nameof(IsEmpty));
        FeedRefreshed?.Invoke(this, EventArgs.Empty);
    }

    private List<ChatFeedItemViewModel> BuildItemsWithStreamDividers(List<ChatFeedItemViewModel> filtered)
    {
        var messageCount = 0;
        var distinctPartitions = new HashSet<string>(StringComparer.Ordinal);
        var hasExplicitStreamOrPastDate = false;
        var todayLocal = DateTime.Now.Date;
        var partitions = new Dictionary<ChatFeedMessageItemViewModel, (string Key, string Label, bool IsStream)>(ReferenceEqualityComparer.Instance);

        foreach (var item in filtered)
        {
            if (item is not ChatFeedMessageItemViewModel msg)
            {
                continue;
            }

            messageCount++;
            var partition = ResolveMessagePartition(msg);
            partitions[msg] = partition;
            distinctPartitions.Add(partition.Key);

            if (partition.IsStream || msg.TimestampUtc.ToLocalTime().Date != todayLocal)
            {
                hasExplicitStreamOrPastDate = true;
            }
        }

        if (messageCount == 0 || (distinctPartitions.Count <= 1 && !hasExplicitStreamOrPastDate))
        {
            return filtered;
        }

        var target = new List<ChatFeedItemViewModel>(filtered.Count + distinctPartitions.Count);
        var occurrenceByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        string? currentPartitionKey = null;

        foreach (var item in filtered)
        {
            if (item is ChatFeedMessageItemViewModel msg
                && partitions.TryGetValue(msg, out var partition)
                && !string.Equals(currentPartitionKey, partition.Key, StringComparison.Ordinal))
            {
                currentPartitionKey = partition.Key;
                var occurrence = occurrenceByKey.TryGetValue(partition.Key, out var count) ? count : 0;
                occurrenceByKey[partition.Key] = occurrence + 1;
                target.Add(GetOrCreateDivider($"{partition.Key}#{occurrence}", partition.Label, partition.IsStream));
            }

            target.Add(item);
        }

        return target;
    }

    private ChatFeedStreamDividerItemViewModel GetOrCreateDivider(string key, string label, bool isStream)
    {
        if (_streamDividers.TryGetValue(key, out var existing)
            && string.Equals(existing.Label, label, StringComparison.Ordinal))
        {
            return existing;
        }

        var created = new ChatFeedStreamDividerItemViewModel(key, label, isStream);
        _streamDividers[key] = created;
        return created;
    }

    private (string Key, string Label, bool IsStream) ResolveMessagePartition(ChatFeedMessageItemViewModel msg)
    {
        if (msg.BroadcastId is { } broadcastId)
        {
            var startLocal = (msg.StreamStartedAtUtc ?? msg.TimestampUtc).ToLocalTime();
            return ($"broadcast:{broadcastId:N}", FormatStreamLabel(startLocal, msg.StreamTitle), true);
        }

        if (!string.IsNullOrWhiteSpace(msg.StreamId))
        {
            var startLocal = (msg.StreamStartedAtUtc ?? msg.TimestampUtc).ToLocalTime();
            return ($"stream:{msg.Platform}:{msg.StreamId}", FormatStreamLabel(startLocal, msg.StreamTitle), true);
        }

        if (TryMatchKnownBroadcast(msg, out var matchedBroadcast, out var matchedPlatform))
        {
            var startedAt = matchedPlatform.StartedAt != default ? matchedPlatform.StartedAt : matchedBroadcast.StartedAt;
            var title = !string.IsNullOrWhiteSpace(matchedPlatform.Title) ? matchedPlatform.Title : matchedBroadcast.Title;
            var label = FormatStreamLabel(startedAt.ToLocalTime().DateTime, title);
            return ($"broadcast:{matchedBroadcast.Id:N}", label, true);
        }

        if (!string.IsNullOrWhiteSpace(msg.ChatSessionId))
        {
            var local = msg.TimestampUtc.ToLocalTime();
            return ($"session:{msg.Platform}:{msg.ChatSessionId}", $"Эфир {local.ToString("dd.MM", UiCulture.Russian)}", true);
        }

        var localDate = msg.TimestampUtc.ToLocalTime().Date;
        return ($"date:{localDate:yyyy-MM-dd}", localDate.ToString("d MMMM yyyy", UiCulture.Russian), false);
    }

    private bool TryMatchKnownBroadcast(
        ChatFeedMessageItemViewModel msg,
        out BroadcastRecord matchedBroadcast,
        out BroadcastPlatformRecord matchedPlatform)
    {
        matchedBroadcast = null!;
        matchedPlatform = null!;

        if (_knownBroadcasts.Count == 0)
        {
            return false;
        }

        var msgOffset = new DateTimeOffset(DateTime.SpecifyKind(msg.TimestampUtc, DateTimeKind.Utc));
        var grace = TimeSpan.FromMinutes(5);

        foreach (var broadcast in _knownBroadcasts)
        {
            foreach (var platform in broadcast.Platforms)
            {
                if (platform.Platform != msg.Platform || !ChannelMatchesPlatformRecord(msg, platform))
                {
                    continue;
                }

                var start = (platform.StartedAt != default ? platform.StartedAt : broadcast.StartedAt) - grace;
                var rawEnd = platform.EndedAt > platform.StartedAt
                    ? platform.EndedAt
                    : (broadcast.EndedAt > broadcast.StartedAt ? broadcast.EndedAt : platform.StartedAt);
                var end = rawEnd + grace;
                if (msgOffset >= start && msgOffset <= end)
                {
                    matchedBroadcast = broadcast;
                    matchedPlatform = platform;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ChannelMatchesPlatformRecord(ChatFeedMessageItemViewModel msg, BroadcastPlatformRecord platform)
    {
        if (!string.IsNullOrWhiteSpace(platform.ChannelId) && !string.IsNullOrWhiteSpace(msg.Key.ChannelId))
        {
            return string.Equals(platform.ChannelId, msg.Key.ChannelId, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(platform.Channel) && !string.IsNullOrWhiteSpace(msg.Channel))
        {
            return string.Equals(platform.Channel, msg.Channel, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string FormatStreamLabel(DateTime startLocal, string? title)
    {
        var stamp = startLocal.ToString("dd.MM · HH:mm", UiCulture.Russian);
        var trimmedTitle = title?.Trim();
        return string.IsNullOrEmpty(trimmedTitle)
            ? $"Стрим {stamp}"
            : $"Стрим {stamp} – {trimmedTitle}";
    }

    private void SyncVisibleItems(List<ChatFeedItemViewModel> target)
    {
        if (target.Count == 0)
        {
            Items.Clear();
            return;
        }

        var targetSet = new HashSet<ChatFeedItemViewModel>(target, ReferenceEqualityComparer.Instance);
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (!targetSet.Contains(Items[i]))
            {
                Items.RemoveAt(i);
            }
        }

        for (var i = 0; i < target.Count; i++)
        {
            var expected = target[i];
            if (i >= Items.Count)
            {
                Items.Add(expected);
                continue;
            }

            if (ReferenceEquals(Items[i], expected))
            {
                continue;
            }

            var existingIndex = Items.IndexOf(expected);
            if (existingIndex > i)
            {
                Items.Move(existingIndex, i);
            }
            else
            {
                Items.Insert(i, expected);
            }
        }

        while (Items.Count > target.Count)
        {
            Items.RemoveAt(Items.Count - 1);
        }
    }

    private static bool ShouldClearItem(
        ChatFeedItemViewModel item,
        StreamingPlatform platform,
        string? channelFilter,
        DateTime cutoffUtc)
    {
        return item switch
        {
            ChatFeedMessageItemViewModel msg => msg.Platform == platform
                && msg.TimestampUtc <= cutoffUtc
                && (channelFilter is null
                    || string.Equals(msg.Key.ChannelId, channelFilter, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(msg.Channel, channelFilter, StringComparison.OrdinalIgnoreCase)),
            ChatFeedGapItemViewModel gap => gap.Platform == platform
                && gap.DetectedAtUtc.UtcDateTime <= cutoffUtc
                && (channelFilter is null
                    || string.Equals(gap.ChannelId, channelFilter, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(gap.Channel, channelFilter, StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    private static bool ScopeMatchesMessage(ChatHistoryScope scope, ChatFeedMessageItemViewModel message)
    {
        if (message.Platform != scope.Platform)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(scope.SessionScopeId)
            && !string.IsNullOrWhiteSpace(message.ChatSessionId)
            && !string.Equals(message.ChatSessionId, scope.SessionScopeId, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(scope.ChannelId) && string.IsNullOrWhiteSpace(scope.ChannelName))
        {
            return true;
        }

        return (!string.IsNullOrWhiteSpace(scope.ChannelId)
                && (string.Equals(message.Key.ChannelId, scope.ChannelId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(message.Channel, scope.ChannelId, StringComparison.OrdinalIgnoreCase)))
            || (!string.IsNullOrWhiteSpace(scope.ChannelName)
                && (string.Equals(message.Key.ChannelId, scope.ChannelName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(message.Channel, scope.ChannelName, StringComparison.OrdinalIgnoreCase)));
    }

    public sealed record ChatSourceStatus(StreamingPlatform Platform, string PlatformName, string StateText, string? ActionLabel, bool Connect)
    {
        public bool HasAction => ActionLabel is not null;
        public string Text => $"{PlatformName} · {StateText}";
        public string ActionAutomationName => $"{PlatformName}. {ActionLabel}";
    }
}

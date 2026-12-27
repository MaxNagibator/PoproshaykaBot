using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Infrastructure.Logging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.YouTube.Chat.InnerTube;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeChatIngestionService
    : IHostedComponent, IYouTubeChatDiagnostics, IDisposable
{
    private static readonly TimeSpan WaitingBroadcastInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumStreamReconnectFloor = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RapidCloseThreshold = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinimumRestInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuotaWaitCheckCap = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan[] RapidCloseDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
    ];
    private static readonly TimeSpan[] TransientBackoffSteps =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    private readonly IYouTubeLiveChatReader _chatReader;
    private readonly IYouTubeActiveBroadcastSource _streamMonitor;
    private readonly YouTubeSessionContext _sessionContext;
    private readonly IPlatformAuthService _authService;
    private readonly YouTubeAccountsStore _accountsStore;
    private readonly IYouTubeQuotaGovernor _quotaGovernor;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<YouTubeChatIngestionService> _logger;
    private readonly YouTubeSettingsStore? _settingsStore;
    private readonly CompositeYouTubeLiveChatReader? _compositeReader;
    private readonly YouTubeChatConnectionStatus _status;
    private readonly YouTubeChatReadSession _readSession;
    private readonly YouTubeChatBatchProcessor _batchProcessor;

    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _waitCts;
    private Task? _loopTask;
    private IDisposable? _broadcastSub;
    private IDisposable? _authSub;
    private bool _settingsSubscribed;


    private bool _wakePending;
    private EndedChat? _endedChat;
    private bool _isRunning;
    private bool _disposed;

    public YouTubeChatIngestionService(
        IYouTubeLiveChatReader chatReader,
        YouTubeChatMessageMapper mapper,
        IYouTubeActiveBroadcastSource streamMonitor,
        YouTubeSessionContext sessionContext,
        [FromKeyedServices(StreamingPlatform.YouTube)] IPlatformAuthService authService,
        YouTubeAccountsStore accountsStore,
        IYouTubeQuotaGovernor quotaGovernor,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<YouTubeChatIngestionService> logger,
        YouTubeSettingsStore? settingsStore = null,
        IYouTubeSentMessageTracker? sentMessageTracker = null)
    {
        _chatReader = chatReader;
        _streamMonitor = streamMonitor;
        _sessionContext = sessionContext;
        _authService = authService;
        _accountsStore = accountsStore;
        _quotaGovernor = quotaGovernor;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _logger = logger;
        _settingsStore = settingsStore;
        _compositeReader = chatReader as CompositeYouTubeLiveChatReader;
        _status = new(_sync, eventBus, () => _disposed, timeProvider);
        _readSession = new(_sync, streamMonitor, eventBus, timeProvider);
        _batchProcessor = new(
            mapper,
            eventBus,
            timeProvider,
            logger,
            sentMessageTracker,
            _readSession,
            () => _disposed,
            _status);
    }

    internal YouTubeChatIngestionService(
        IYouTubeLiveChatStreamClient streamClient,
        IYouTubeLiveChatPollingClient pollingClient,
        YouTubeChatMessageMapper mapper,
        IYouTubeActiveBroadcastSource streamMonitor,
        YouTubeSessionContext sessionContext,
        [FromKeyedServices(StreamingPlatform.YouTube)] IPlatformAuthService authService,
        YouTubeAccountsStore accountsStore,
        IYouTubeQuotaGovernor quotaGovernor,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<YouTubeChatIngestionService> logger,
        YouTubeSettingsStore? settingsStore = null,
        IYouTubeSentMessageTracker? sentMessageTracker = null)
        : this(
            CreateOfficialCompositeReader(streamClient, pollingClient, timeProvider),
            mapper,
            streamMonitor,
            sessionContext,
            authService,
            accountsStore,
            quotaGovernor,
            eventBus,
            timeProvider,
            logger,
            settingsStore,
            sentMessageTracker)
    {
    }

    public string Name => "Чтение чата YouTube";

    public int StartOrder => 300;

    public bool IsConnected
    {
        get
        {
            lock (_sync)
            {
                return _isRunning && _status.IsConnected;
            }
        }
    }

    public async Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (_disposed || _loopTask is not null)
                {
                    return;
                }

                _runCts = new();
                _endedChat = null;
                _wakePending = false;
                _isRunning = true;
                _broadcastSub ??= _eventBus.Subscribe<YouTubeActiveBroadcastChanged>(OnActiveBroadcastChangedAsync);
                _authSub ??= _eventBus.Subscribe<PlatformAuthorizationRefreshed>(OnAuthorizationRefreshed);
                _sessionContext.Changed += OnSessionContextChanged;

                if (_settingsStore is not null && !_settingsSubscribed)
                {
                    _settingsStore.Changed += Wake;
                    _settingsSubscribed = true;
                }

                _loopTask = RunLoopAsync(_runCts.Token);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        CancellationTokenSource? runCts;
        Task? loopTask;
        IDisposable? broadcastSub;
        IDisposable? authSub;
        bool unsubscribeSettings;

        lock (_sync)
        {
            runCts = _runCts;
            _runCts = null;
            loopTask = _loopTask;
            _loopTask = null;
            broadcastSub = _broadcastSub;
            _broadcastSub = null;
            authSub = _authSub;
            _authSub = null;
            unsubscribeSettings = _settingsSubscribed;
            _settingsSubscribed = false;
            _isRunning = false;
            _readSession.CloseOrigin();
            _status.Stopped();
        }

        if (unsubscribeSettings && _settingsStore is not null)
        {
            _settingsStore.Changed -= Wake;
        }

        _sessionContext.Changed -= OnSessionContextChanged;
        broadcastSub?.Dispose();
        authSub?.Dispose();

        if (runCts is not null)
        {
            await runCts.CancelAsync().ConfigureAwait(false);
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runCts?.IsCancellationRequested == true)
            {
            }
        }

        runCts?.Dispose();
        await ClearAndAwaitHoldDrainAsync().ConfigureAwait(false);
        await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        await _status.PublishIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public YouTubeChatStatus CaptureDiagnostics() => _status.CaptureDiagnostics();

    public void Dispose()
    {
        CancellationTokenSource? runCts;
        CancellationTokenSource? waitCts;
        CancellationTokenSource? activeStreamCts;
        IDisposable? broadcastSub;
        IDisposable? authSub;
        bool unsubscribeSettings;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isRunning = false;
            _status.Stopped();
            _readSession.CloseOrigin();
            runCts = _runCts;
            _runCts = null;
            waitCts = _waitCts;
            activeStreamCts = _readSession.ActiveReadCancellation;
            broadcastSub = _broadcastSub;
            _broadcastSub = null;
            authSub = _authSub;
            _authSub = null;
            unsubscribeSettings = _settingsSubscribed;
            _settingsSubscribed = false;
        }

        if (unsubscribeSettings && _settingsStore is not null)
        {
            _settingsStore.Changed -= Wake;
        }

        _sessionContext.Changed -= OnSessionContextChanged;
        broadcastSub?.Dispose();
        authSub?.Dispose();

        CancelIfPresent(runCts);
        runCts?.Dispose();
        CancelIfPresent(activeStreamCts);
        CancelIfPresent(waitCts);

        _batchProcessor.Dispose();
    }

    internal async Task<TimeSpan> RunSingleIterationAsync(CancellationToken ct)
    {
        var delay = await RunSingleIterationCoreAsync(ct).ConfigureAwait(false);
        await _status.PublishIfChangedAsync(ct).ConfigureAwait(false);
        return delay;
    }

    private async Task<TimeSpan> RunSingleIterationCoreAsync(CancellationToken ct)
    {
        var broadcast = _streamMonitor.CurrentBroadcast;
        var broadcastKey = YouTubeChatReadSession.GetBroadcastKey(broadcast);
        var session = _sessionContext.Current;
        using var _ = PlatformAuthRequestOptions.UseContext(session?.BotContextId);

        if (_endedChat is { } ended)
        {
            var remaining = ended.RetryAtUtc - _timeProvider.GetUtcNow();
            if (!ReferenceEquals(session, ended.Session) || !YouTubeChatReadSession.BroadcastMatches(broadcast, ended.Broadcast))
            {
                _endedChat = null;
            }
            else if (remaining > TimeSpan.Zero)
            {
                return remaining;
            }
        }

        var isDisabledForTarget = broadcast is { IsChatDisabled: true }
            && !string.IsNullOrWhiteSpace(broadcast.ChannelId)
            && (session?.TargetChannelId is not { Length: > 0 } targetId
                || string.Equals(broadcast.ChannelId, targetId, StringComparison.Ordinal));

        if (broadcast is null
            || string.IsNullOrWhiteSpace(broadcast.ChannelId)
            || (session?.TargetChannelId is { Length: > 0 } expectedTarget
                && !string.Equals(broadcast.ChannelId, expectedTarget, StringComparison.Ordinal))
            || broadcastKey is null)
        {
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);

            var disabledBroadcast = isDisabledForTarget ? broadcast : null;
            if (_status.WaitForBroadcast(session?.ChannelLabel, disabledBroadcast?.VideoId, isDisabledForTarget)
                && disabledBroadcast is { VideoId: { } disabledVideoId, ChannelId: { } disabledChannelId })
            {
                CoreLog.YouTubeChatIngestionDisabled(_logger, disabledVideoId, disabledChannelId);
            }

            return WaitingBroadcastInterval;
        }

        _status.ClearDisabledBroadcast();

        var channelLabel = session?.ChannelLabel;

        if (string.IsNullOrWhiteSpace(channelLabel))
        {
            channelLabel = broadcast.ChannelId;
        }

        var botChannelId = session?.BotChannelId;

        if (string.IsNullOrWhiteSpace(botChannelId))
        {
            botChannelId = _accountsStore.Load(PlatformAuthRole.Bot, session?.BotContextId).ChannelId;
        }

        var broadcasterChannelId = broadcast.ChannelId;

        var isSharedAccount = !string.IsNullOrWhiteSpace(botChannelId)
            && !string.IsNullOrWhiteSpace(broadcasterChannelId)
            && string.Equals(botChannelId, broadcasterChannelId, StringComparison.Ordinal);

        var target = new YouTubeChatTarget(
            broadcast.VideoId,
            broadcast.LiveChatId,
            broadcasterChannelId,
            YouTubeChatMode.LiveChat,
            RequiresOfficialMessageIds: isSharedAccount);

        YouTubeChatSessionCursor cursor;
        bool switchedChat;

        lock (_sync)
        {
            var selection = _readSession.SelectCursor(broadcastKey, broadcasterChannelId);
            cursor = selection.Cursor;
            switchedChat = selection.SwitchedChat;
            _status.SelectChat(channelLabel, broadcastKey, selection.NewCursor);
        }

        if (switchedChat)
        {
            await ClearAndAwaitHoldDrainAsync().ConfigureAwait(false);
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
        }

        var selectedTransport = _compositeReader is not null
            ? _compositeReader.SelectTransport(target)
            : _chatReader.TransportKind;

        if (selectedTransport == YouTubeChatTransportKind.None)
        {
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);

            _status.WaitForTransport(ConnectionState.Connecting, ChatReadIssue.WaitingForActiveBroadcast, _timeProvider.GetUtcNow());

            return WaitingBroadcastInterval;
        }

        if (IsOfficialTransport(selectedTransport))
        {
            var botContextId = AuthContextIds.Normalize(session?.BotContextId);
            var botToken = AuthContextIds.IsDefault(botContextId)
                ? await _authService.GetAccessTokenAsync(PlatformAuthRole.Bot, false, ct).ConfigureAwait(false)
                : await _authService.GetAccessTokenAsync(PlatformAuthRole.Bot, botContextId, false, ct).ConfigureAwait(false);

            if (!ReferenceEquals(session, _sessionContext.Current))
            {
                return TimeSpan.Zero;
            }

            if (string.IsNullOrWhiteSpace(botToken))
            {
                await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);

                _status.WaitForTransport(ConnectionState.Disconnected, ChatReadIssue.MissingBotAuth, _timeProvider.GetUtcNow());

                return WaitingBroadcastInterval;
            }
        }

        var streamScope = CreateActiveStreamScope(broadcast, ct);

        if (streamScope is null)
        {
            return TimeSpan.Zero;
        }

        using var streamCts = streamScope.Value.Cts;
        var shouldRefreshLiveSnapshot = false;
        TimeSpan resultDelay;

        try
        {
            if (!ReferenceEquals(session, _sessionContext.Current) || !_readSession.IsBroadcastCurrent(broadcast))
            {
                await ResetInactiveStateAsync(ct).ConfigureAwait(false);
                return TimeSpan.Zero;
            }

            var stepResult = await ExecuteTransportStepAsync(
                    target,
                    selectedTransport,
                    broadcast,
                    cursor,
                    channelLabel,
                    session,
                    botChannelId,
                    streamCts.Token,
                    ct)
                .ConfigureAwait(false);

            shouldRefreshLiveSnapshot = stepResult.RefreshSnapshot;
            resultDelay = stepResult.Delay;
        }
        catch (OperationCanceledException) when (streamCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            await ResetInactiveStateAsync(ct).ConfigureAwait(false);
            return TimeSpan.Zero;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InnerTubeChatException or YouTubeApiException or HttpRequestException
            && !ReferenceEquals(session, _sessionContext.Current))
        {
            await ResetInactiveStateAsync(ct).ConfigureAwait(false);
            return TimeSpan.Zero;
        }
        catch (InnerTubeChatException ex)
        {
            var outcome = _compositeReader is not null
                ? _compositeReader.HandleInnerTubeFailure(target, ex)
                : ClassifyStandaloneInnerTubeFailure(target.VideoId, ex);

            if (!outcome.LiveStreamEnded)
            {
                if (outcome.ResetCursorOnly)
                {
                    return await HandleInvalidPageTokenAsync(broadcast, cursor, selectedTransport, channelLabel, ex, ct).ConfigureAwait(false);
                }

                if (outcome.RequiresBotAuth)
                {
                    await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);

                    _status.WaitForTransport(ConnectionState.Disconnected, ChatReadIssue.MissingBotAuth, _timeProvider.GetUtcNow());

                    return WaitingBroadcastInterval;
                }

                if (outcome.SwitchedToFallback)
                {
                    _status.RecordFallback($"InnerTube.{ex.Kind}");
                    return TimeSpan.FromSeconds(1);
                }

                return HandleTransientFailure(ex, ChatReadIssue.TransientError, countTowardsGrpcFallback: false);
            }

            CoreLog.YouTubeInnerTubeChatEnded(_logger, cursor.LiveChatId);
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
            shouldRefreshLiveSnapshot = _readSession.IsBroadcastCurrent(broadcast);
            resultDelay = MinimumStreamReconnectFloor;
        }
        catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.InvalidPageToken)
        {
            return await HandleInvalidPageTokenAsync(broadcast, cursor, selectedTransport, channelLabel, ex, ct).ConfigureAwait(false);
        }
        catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.LiveChatEnded)
        {
            _logger.LogInformation(ex, "YouTube чат {LiveChatId} недоступен", cursor.LiveChatId);
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
            shouldRefreshLiveSnapshot = _readSession.IsBroadcastCurrent(broadcast);
            resultDelay = MinimumStreamReconnectFloor;
        }
        catch (YouTubeApiException ex) when (ex.Kind is YouTubeApiErrorKind.QuotaExceeded or YouTubeApiErrorKind.LocalQuotaBudgetReached)
        {
            return await HandleQuotaExceededAsync(ex.Kind == YouTubeApiErrorKind.QuotaExceeded, ct).ConfigureAwait(false);
        }
        catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.TransportUnsupported)
        {
            SwitchToRestFallback("транспорт gRPC StreamList не поддерживается");
            return TimeSpan.FromSeconds(1);
        }
        catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.Unauthorized)
        {
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
            return HandleTransientFailure(ex, ChatReadIssue.MissingBotAuth, countTowardsGrpcFallback: false);
        }
        catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.RateLimitExceeded)
        {
            return HandleTransientFailure(ex, ChatReadIssue.TransientError, countTowardsGrpcFallback: false);
        }
        catch (Exception ex) when (ex is YouTubeApiException or HttpRequestException)
        {
            return HandleTransientFailure(
                ex,
                ChatReadIssue.TransientError,
                countTowardsGrpcFallback: selectedTransport == YouTubeChatTransportKind.OfficialGrpc);
        }
        finally
        {
            _readSession.CompleteRead(streamScope.Value);
        }

        if (!shouldRefreshLiveSnapshot)
        {
            _endedChat = null;
            return resultDelay;
        }

        if (!ReferenceEquals(session, _sessionContext.Current) || !_readSession.IsBroadcastCurrent(broadcast))
        {
            return TimeSpan.Zero;
        }

        var now = _timeProvider.GetUtcNow();
        var firstEnd = _endedChat is null;
        _endedChat = new(broadcast, session, now + WaitingBroadcastInterval);
        _status.RecordChatEnd(firstEnd);
        _status.WaitForTransport(ConnectionState.Connecting, ChatReadIssue.WaitingForActiveBroadcast, now);
        if (firstEnd)
        {
            await _streamMonitor.RefreshLiveSnapshotAsync(ct).ConfigureAwait(false);
        }

        return _readSession.IsBroadcastCurrent(broadcast) ? WaitingBroadcastInterval : TimeSpan.Zero;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;

            lock (_sync)
            {
                _wakePending = false;
            }

            try
            {
                delay = await RunSingleIterationAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
            {
                break;
            }
            catch (ObjectDisposedException) when (_disposed)
            {
                break;
            }
            catch (Exception ex)
            {
                delay = TransientBackoffSteps[0];
                _logger.LogWarning(ex, "YouTubeChatIngestionService: непредвиденная ошибка цикла чтения");
            }

            if (delay > TimeSpan.Zero)
            {
                await DelayInterruptibleAsync(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<IterationStepResult> ExecuteTransportStepAsync(
        YouTubeChatTarget target,
        YouTubeChatTransportKind selectedTransport,
        YouTubeBroadcastSummary broadcast,
        YouTubeChatSessionCursor cursor,
        string channelLabel,
        YouTubeSessionState? session,
        string? botChannelId,
        CancellationToken streamCt,
        CancellationToken loopCt)
    {
        var openedAt = _timeProvider.GetUtcNow();
        var defaultPolling = selectedTransport == YouTubeChatTransportKind.OfficialRest
            ? MinimumRestInterval
            : MinimumStreamReconnectFloor;
        var lastPollingInterval = defaultPolling;
        var sawChatEnded = false;

        lock (_sync)
        {
            _status.OpenTransport(selectedTransport, _readSession.HasStarted, target.RequiresOfficialMessageIds);
        }

        await _status.PublishIfChangedAsync(loopCt).ConfigureAwait(false);

        if (!ReferenceEquals(session, _sessionContext.Current))
        {
            return new(TimeSpan.Zero, RefreshSnapshot: false);
        }

        var maxBatches = selectedTransport == YouTubeChatTransportKind.OfficialGrpc
            || (_compositeReader is null && _chatReader.IsServerStream)
            ? (int?)null
            : 1;

        var candidateCursorToken = cursor.GetCursorTokenFor(selectedTransport, target.Mode);
        var batches = _compositeReader is not null
            ? _compositeReader.ReadSelectedTransportAsync(target, selectedTransport, candidateCursorToken, maxBatches, streamCt)
            : _chatReader.ReadBatchesAsync(target, candidateCursorToken, maxBatches, streamCt);

        var transitionCommitted = false;
        var previousEmptyStreams = cursor.EmptyGrpcStreams;
        cursor.EmptyGrpcStreams = 0;
        var idleStream = selectedTransport == YouTubeChatTransportKind.OfficialGrpc;
        var origin = _readSession.GetOrigin(broadcast, cursor.LiveChatId);

        await foreach (var batch in batches.WithCancellation(streamCt).ConfigureAwait(false))
        {
            if (!ReferenceEquals(session, _sessionContext.Current) || !origin.IsCurrent || !_readSession.IsBroadcastCurrent(broadcast))
            {
                await ResetInactiveStateAsync(loopCt).ConfigureAwait(false);
                return new(TimeSpan.Zero, RefreshSnapshot: false);
            }

            if (!transitionCommitted)
            {
                transitionCommitted = true;
                await CommitTransportTransitionAsync(cursor, selectedTransport, target.Mode, channelLabel, broadcast.ChannelId, loopCt)
                    .ConfigureAwait(false);

                var receivedAt = _timeProvider.GetUtcNow();
                _status.ConfirmTransport(origin, receivedAt);

                await _status.PublishIfChangedAsync(loopCt).ConfigureAwait(false);
                await _readSession.MarkIngestionStartedAsync(origin, receivedAt, loopCt).ConfigureAwait(false);
            }

            if (!ReferenceEquals(session, _sessionContext.Current))
            {
                await ResetInactiveStateAsync(loopCt).ConfigureAwait(false);
                return new(TimeSpan.Zero, RefreshSnapshot: false);
            }

            _compositeReader?.RecordSuccess(selectedTransport);
            var batchOutcome = await _batchProcessor.ProcessBatchAsync(broadcast, cursor, batch, channelLabel, botChannelId, origin, loopCt).ConfigureAwait(false);

            if (batchOutcome.AbortedByBroadcastChange)
            {
                await ResetInactiveStateAsync(loopCt).ConfigureAwait(false);
                return new(TimeSpan.Zero, RefreshSnapshot: false);
            }

            idleStream &= batch.Items.Count == 0 && batch.OfflineAtUtc is null
                && !string.IsNullOrWhiteSpace(batch.NextCursor?.Value ?? batch.NextPageToken);
            lastPollingInterval = selectedTransport == YouTubeChatTransportKind.OfficialRest
                ? GetIdleInterval(batch.PollingInterval, cursor.EmptyRestPages)
                : batch.PollingInterval;
            _status.RecordTransportBatch(lastPollingInterval,
                lastPollingInterval > MinimumRestInterval && lastPollingInterval > batch.PollingInterval);

            if (batchOutcome.SawChatEnded)
            {
                sawChatEnded = true;
                break;
            }
        }

        if (!ReferenceEquals(session, _sessionContext.Current) || !_readSession.IsBroadcastCurrent(broadcast))
        {
            await ResetInactiveStateAsync(loopCt).ConfigureAwait(false);
            return new(TimeSpan.Zero, RefreshSnapshot: false);
        }

        if (sawChatEnded)
        {
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), loopCt).ConfigureAwait(false);
            return new(defaultPolling, RefreshSnapshot: _readSession.IsBroadcastCurrent(broadcast));
        }

        if (selectedTransport == YouTubeChatTransportKind.OfficialGrpc)
        {
            var now = _timeProvider.GetUtcNow();
            var elapsed = now - openedAt;
            var rapidCloses = _status.RecordGrpcClose(elapsed < RapidCloseThreshold, now);

            if (rapidCloses >= 3)
            {
                var index = Math.Clamp(rapidCloses - 3, 0, RapidCloseDelays.Length - 1);
                return new(RapidCloseDelays[index], RefreshSnapshot: false);
            }

            var grpcInterval = lastPollingInterval > MinimumStreamReconnectFloor
                ? lastPollingInterval
                : MinimumStreamReconnectFloor;
            if (idleStream && (transitionCommitted || candidateCursorToken is not null) && elapsed >= RapidCloseThreshold)
            {
                cursor.EmptyGrpcStreams = previousEmptyStreams + 1;
                var previousInterval = grpcInterval;
                grpcInterval = GetIdleInterval(grpcInterval, cursor.EmptyGrpcStreams);
                _status.RecordTransportBatch(grpcInterval, grpcInterval > previousInterval);
            }
            var remainingFloor = MinimumStreamReconnectFloor - elapsed;
            return new(remainingFloor > TimeSpan.Zero ? remainingFloor : grpcInterval, RefreshSnapshot: false);
        }

        _status.RecordTransportClose();

        return new(
            lastPollingInterval > TimeSpan.Zero ? lastPollingInterval : MinimumStreamReconnectFloor,
            RefreshSnapshot: false);
    }

    private static TimeSpan GetIdleInterval(TimeSpan serverInterval, int emptyReads)
    {
        var floor = emptyReads switch
        {
            <= 1 => MinimumRestInterval,
            2 => TimeSpan.FromSeconds(10),
            3 => TimeSpan.FromSeconds(20),
            _ => TimeSpan.FromSeconds(30)
        };
        return serverInterval > floor ? serverInterval : floor;
    }

    private static CompositeYouTubeLiveChatReader CreateOfficialCompositeReader(
        IYouTubeLiveChatStreamClient streamClient,
        IYouTubeLiveChatPollingClient pollingClient,
        TimeProvider timeProvider) =>
        new(
            innerTubeReader: null,
            new OfficialGrpcYouTubeLiveChatReader(streamClient),
            new OfficialRestYouTubeLiveChatReader(pollingClient, timeProvider),
            timeProvider);

    private static bool IsOfficialTransport(YouTubeChatTransportKind transport) =>
        transport is YouTubeChatTransportKind.OfficialGrpc or YouTubeChatTransportKind.OfficialRest;

    private async Task CommitTransportTransitionAsync(
        YouTubeChatSessionCursor cursor,
        YouTubeChatTransportKind nextTransport,
        YouTubeChatMode nextMode,
        string channelLabel,
        string channelId,
        CancellationToken ct)
    {
        var transitionNow = _timeProvider.GetUtcNow();
        bool transportGapDetected;

        lock (_sync)
        {
            transportGapDetected = cursor.PrepareForTransport(nextTransport, nextMode, transitionNow);

            if (transportGapDetected)
            {
                _status.RecordGap();
            }
        }

        if (!transportGapDetected)
        {
            return;
        }

        CoreLog.YouTubeIncompatibleTransportSwitch(_logger, cursor.LiveChatId, nextTransport.ToString());

        await _eventBus.PublishAsync(
            new ChatReadingGapDetected(StreamingPlatform.YouTube, channelLabel, cursor.LiveChatId, transitionNow, channelId),
            ct).ConfigureAwait(false);
    }

    private InnerTubeFailureOutcome ClassifyStandaloneInnerTubeFailure(string? videoId, InnerTubeChatException exception)
    {
        if (exception.Kind == InnerTubeErrorKind.ContinuationInvalidated)
        {
            CoreLog.InnerTubeCursorReset(_logger, videoId, exception.Message);
            return new(SwitchedToFallback: false, ResetCursorOnly: true, LiveStreamEnded: false, RequiresBotAuth: false, ShouldUseTransientBackoff: false);
        }

        return new(
            SwitchedToFallback: false,
            ResetCursorOnly: false,
            LiveStreamEnded: exception.Kind == InnerTubeErrorKind.LiveStreamEnded,
            RequiresBotAuth: false,
            ShouldUseTransientBackoff: exception.Kind != InnerTubeErrorKind.LiveStreamEnded);
    }

    private async Task<TimeSpan> HandleInvalidPageTokenAsync(
        YouTubeBroadcastSummary broadcast,
        YouTubeChatSessionCursor cursor,
        YouTubeChatTransportKind transport,
        string channelLabel,
        Exception exception,
        CancellationToken ct)
    {
        if (!_readSession.IsBroadcastCurrent(broadcast))
        {
            await ResetInactiveStateAsync(ct).ConfigureAwait(false);
            return TimeSpan.Zero;
        }

        // Без курсора сбрасывать нечего. Сохраняем границу выдачи и курсор другого источника.
        if (cursor.GetCursorTokenFor(transport, YouTubeChatMode.LiveChat) is null)
        {
            return HandleTransientFailure(exception, ChatReadIssue.TransientError, countTowardsGrpcFallback: false);
        }

        var nowUtc = _timeProvider.GetUtcNow();
        _status.RecordGap();

        cursor.ResetAfterInvalidToken(nowUtc);

        _logger.LogWarning(
            "YouTube чат {LiveChatId}: курсор сообщений устарел, возможен пропуск старых сообщений при пересинхронизации",
            cursor.LiveChatId);

        await _eventBus.PublishAsync(
            new ChatReadingGapDetected(StreamingPlatform.YouTube, channelLabel, cursor.LiveChatId, nowUtc, broadcast.ChannelId),
            ct).ConfigureAwait(false);

        return MinimumStreamReconnectFloor;
    }

    private async Task<TimeSpan> HandleQuotaExceededAsync(bool exhaustedByServer, CancellationToken ct)
    {
        if (exhaustedByServer)
        {
            _quotaGovernor.MarkExhaustedFromServer(PlatformAuthRole.Bot);
        }

        await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);

        _status.WaitForTransport(ConnectionState.Disconnected, ChatReadIssue.QuotaExhausted, _timeProvider.GetUtcNow());

        var nowUtc = _timeProvider.GetUtcNow();
        var window = PacificQuotaClock.GetWindow(nowUtc);
        var remaining = window.NextResetAtUtc - nowUtc;

        if (remaining <= TimeSpan.Zero)
        {
            return MinimumRestInterval;
        }

        var boundedDelay = remaining > QuotaWaitCheckCap ? QuotaWaitCheckCap : remaining;
        var innerTubeCooldown = _compositeReader?.GetRemainingInnerTubeCooldown();

        if (innerTubeCooldown is { } cooldown && cooldown < boundedDelay)
        {
            return cooldown;
        }

        return boundedDelay;
    }

    private void SwitchToRestFallback(string reason)
    {
        _compositeReader?.SwitchToRestFallback();
        _status.RecordFallback("gRPC.TransportUnsupported");
        _logger.LogWarning("YouTube чат: переключение на REST polling ({Reason}); повторная проба gRPC через 10 мин", reason);
    }

    private TimeSpan HandleTransientFailure(Exception exception, ChatReadIssue issue, bool countTowardsGrpcFallback)
    {
        var switchedToRest = countTowardsGrpcFallback
            && (_compositeReader?.RecordGrpcTransientFailure() ?? false);
        var failures = _status.Reconnect(issue, _timeProvider.GetUtcNow());

        if (switchedToRest)
        {
            _status.RecordFallback("gRPC.TransientError");
            _logger.LogWarning(
                exception,
                "YouTube чат: после серии сбоев gRPC включается резервный REST polling на 10 мин");
            return MinimumStreamReconnectFloor;
        }

        var index = Math.Clamp(failures - 1, 0, TransientBackoffSteps.Length - 1);
        var delay = TransientBackoffSteps[index];

        _logger.LogWarning(
            exception,
            "YouTubeChatIngestionService: сбой чтения чата ({Issue}, попытка #{Failures}), повтор через {DelaySeconds} с",
            issue,
            failures,
            (int)delay.TotalSeconds);

        return delay;
    }

    private async Task OnActiveBroadcastChangedAsync(YouTubeActiveBroadcastChanged @event, CancellationToken cancellationToken)
    {
        var (streamCts, activeReadTask, obsoleteOrigin) = _readSession.ObserveBroadcastChange(@event.ActiveBroadcast);

        if (streamCts is not null)
        {
            try
            {
                await streamCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (activeReadTask is not null)
        {
            await activeReadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (obsoleteOrigin is not null)
        {
            await ClearAndAwaitHoldDrainAsync(obsoleteOrigin).ConfigureAwait(false);
            await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), cancellationToken, obsoleteOrigin).ConfigureAwait(false);
        }

        Wake();
    }

    private YouTubeChatReadSession.ActiveStreamScope? CreateActiveStreamScope(
        YouTubeBroadcastSummary broadcast, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_sync)
        {
            return _disposed ? null : _readSession.OpenRead(broadcast, ct);
        }
    }

    private async Task ResetInactiveStateAsync(CancellationToken ct)
    {
        await ClearAndAwaitHoldDrainAsync().ConfigureAwait(false);
        await _readSession.MarkIngestionStoppedAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);

        _status.ResetInactive();

        await _status.PublishIfChangedAsync(ct).ConfigureAwait(false);
    }

    private void OnAuthorizationRefreshed(PlatformAuthorizationRefreshed @event)
    {
        if (@event.Platform == StreamingPlatform.YouTube && @event.Role == PlatformAuthRole.Bot)
        {
            Wake();
        }
    }

    private void OnSessionContextChanged(object? sender, EventArgs e)
    {
        CancellationTokenSource? active;
        lock (_sync)
        {
            _readSession.CloseOrigin();
            active = _readSession.ActiveReadCancellation;
        }

        CancelIfPresent(active);
        Wake();
    }

    private void Wake()
    {
        CancellationTokenSource? waitCts;

        lock (_sync)
        {
            _wakePending = true;
            waitCts = _waitCts;
        }

        CancelIfPresent(waitCts);
    }

    private static void CancelIfPresent(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task DelayInterruptibleAsync(TimeSpan delay, CancellationToken ct)
    {
        CancellationTokenSource? waitCts;

        lock (_sync)
        {
            if (_disposed || ct.IsCancellationRequested || _wakePending)
            {
                _wakePending = false;
                return;
            }

            try
            {
                waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _waitCts = waitCts;
            }
            catch (ObjectDisposedException) when (_disposed)
            {
                return;
            }
        }

        try
        {
            await Task.Delay(delay, _timeProvider, waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested || _disposed)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_waitCts, waitCts))
                {
                    _waitCts = null;
                }
            }

            waitCts.Dispose();
        }
    }

    private async Task ClearAndAwaitHoldDrainAsync(ChatOrigin? obsoleteOrigin = null)
    {
        YouTubeChatEchoBuffer.DetachedDrain drain;

        lock (_sync)
        {
            if (obsoleteOrigin is not null && !_readSession.OwnsOrigin(obsoleteOrigin))
            {
                return;
            }

            drain = _batchProcessor.DetachEchoDrain();
        }

        await drain.CancelAndWaitAsync().ConfigureAwait(false);
    }

    private readonly record struct IterationStepResult(TimeSpan Delay, bool RefreshSnapshot);

    private sealed record EndedChat(YouTubeBroadcastSummary Broadcast, YouTubeSessionState? Session, DateTimeOffset RetryAtUtc);
}

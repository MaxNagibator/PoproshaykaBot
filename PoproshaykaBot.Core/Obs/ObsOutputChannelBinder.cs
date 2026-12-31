using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Text.Json;

namespace PoproshaykaBot.Core.Obs;

public sealed class ObsOutputChannelBinder(
    IObsWebSocketClient client,
    ObsIntegrationStore obsStore,
    ChannelCatalogStore catalogStore,
    ILogger<ObsOutputChannelBinder> logger,
    IChannelSwitchCoordinator? switchCoordinator = null,
    IBotConnectionController? connectionController = null,
    IChatPlatformRegistry? platformRegistry = null,
    ITargetChannelProvider? targetChannelProvider = null,
    IEventBus? eventBus = null,
    AutomaticMessageDispatcher? automaticMessages = null,
    IYouTubeActiveBroadcastSource? youtube = null,
    TimeProvider? clock = null)
    : IAppLifetimeComponent, IDisposable
{
    private const string StreamStateChangedEvent = "StreamStateChanged";
    private const string OutputStateChangedEvent = "OutputStateChanged";

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _processGate = new(1, 1);
    private readonly HashSet<string> _activeSecondaryOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _stoppedSecondaryOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<StreamingPlatform, (string OutputName, bool IsPrimaryStream)> _pendingReconnectAfterDisconnect = [];
    private CancellationTokenSource? _runCts;
    private IDisposable? _connectionSubscription;
    private Task _pendingWork = Task.CompletedTask;
    private bool _lastPrimaryStreamActive;
    private long _connectionGeneration;
    private bool _disposed;

    public string Name => "OBS автопереключение канала по выходу";

    public int StartOrder => 13;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancellationTokenSource? oldCts;
        IDisposable? oldSub;
        lock (_stateLock)
        {
            oldCts = _runCts;
            _runCts = new CancellationTokenSource();
            _lastPrimaryStreamActive = false;
            _activeSecondaryOutputs.Clear();
            _stoppedSecondaryOutputs.Clear();
            _connectionGeneration = client.ConnectionGeneration;
            _pendingReconnectAfterDisconnect.Clear();
            oldSub = _connectionSubscription;
            _connectionSubscription = eventBus?.Subscribe<PlatformConnectionChanged>(OnPlatformConnectionChanged);
        }

        oldSub?.Dispose();
        if (oldCts is not null)
        {
            await oldCts.CancelAsync().ConfigureAwait(false);
            oldCts.Dispose();
        }

        client.EventReceived += OnObsEventReceived;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        client.EventReceived -= OnObsEventReceived;

        CancellationTokenSource? runCts;
        IDisposable? sub;
        Task pending;
        lock (_stateLock)
        {
            runCts = _runCts;
            _runCts = null;
            sub = _connectionSubscription;
            _connectionSubscription = null;
            _pendingReconnectAfterDisconnect.Clear();
            pending = _pendingWork;
        }

        sub?.Dispose();
        if (runCts is not null)
        {
            await runCts.CancelAsync().ConfigureAwait(false);
            runCts.Dispose();
        }

        try
        {
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Ожидание фоновой обработки старта выхода OBS завершилось с ошибкой");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        client.EventReceived -= OnObsEventReceived;

        CancellationTokenSource? runCts;
        IDisposable? sub;
        lock (_stateLock)
        {
            runCts = _runCts;
            _runCts = null;
            sub = _connectionSubscription;
            _connectionSubscription = null;
            _pendingReconnectAfterDisconnect.Clear();
        }

        sub?.Dispose();
        if (runCts is not null)
        {
            runCts.Cancel();
            runCts.Dispose();
        }

        _processGate.Dispose();
    }

    internal Task WaitPendingAsync()
    {
        lock (_stateLock)
        {
            return _pendingWork;
        }
    }

    private void OnObsEventReceived(object? sender, ObsWebSocketEventArgs e)
    {
        lock (_stateLock)
        {
            var generation = client.ConnectionGeneration;
            if (_connectionGeneration != generation)
            {
                _connectionGeneration = generation;
                _lastPrimaryStreamActive = false;
                _activeSecondaryOutputs.Clear();
                _stoppedSecondaryOutputs.Clear();
                _pendingReconnectAfterDisconnect.Clear();
            }
        }

        if (string.Equals(e.EventType, StreamStateChangedEvent, StringComparison.Ordinal))
        {
            HandlePrimaryStreamEvent(e);
            return;
        }

        if (ObsMultistreamOutputsClient.TryParseVendorEvent(e, out var vendorEvent) && vendorEvent is not null)
        {
            HandleSecondaryOutputChange(vendorEvent.OutputName, vendorEvent.Kind == ObsSecondaryOutputEventKind.Started,
                confirmedStopped: vendorEvent.Kind == ObsSecondaryOutputEventKind.Stopped);
            return;
        }

        if (string.Equals(e.EventType, OutputStateChangedEvent, StringComparison.Ordinal))
        {
            HandleStandardOutputEvent(e);
        }
    }

    private void HandlePrimaryStreamEvent(ObsWebSocketEventArgs e)
    {
        if (e.EventData is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("outputActive", out var activeElement)
            || activeElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return;
        }

        var active = activeElement.GetBoolean();
        bool shouldTrigger;
        lock (_stateLock)
        {
            var wasActive = _lastPrimaryStreamActive;
            _lastPrimaryStreamActive = active;
            shouldTrigger = active && !wasActive;
            if (!active)
            {
                RemovePendingReconnectForOutputLocked(ObsOutputNames.PrimaryStreamDisplayName, isPrimaryStream: true);
            }
        }

        if (shouldTrigger)
        {
            QueueOutputStarted(ObsOutputNames.PrimaryStreamDisplayName, isPrimaryStream: true);
        }
    }

    private void HandleStandardOutputEvent(ObsWebSocketEventArgs e)
    {
        if (e.EventData is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("outputName", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || !data.TryGetProperty("outputActive", out var activeElement)
            || activeElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return;
        }

        var rawName = nameElement.GetString();
        if (ObsOutputNames.IsIgnoredStandardOutput(rawName))
        {
            return;
        }

        var normalizedName = ObsMultistreamOutputsClient.NormalizeOutputName(rawName!);
        var confirmedStopped = data.TryGetProperty("outputState", out var state)
            && state.ValueKind == JsonValueKind.String
            && state.ValueEquals("OBS_WEBSOCKET_OUTPUT_STOPPED");
        HandleSecondaryOutputChange(normalizedName, activeElement.GetBoolean(), confirmedStopped);
    }

    private void HandleSecondaryOutputChange(string outputName, bool started, bool confirmedStopped)
    {
        if (string.IsNullOrWhiteSpace(outputName))
        {
            return;
        }

        var trimmed = outputName.Trim();
        bool shouldTrigger;
        CancellationToken? stopToken = null;
        var primaryActive = false;
        lock (_stateLock)
        {
            if (started)
            {
                _stoppedSecondaryOutputs.Remove(trimmed);
                shouldTrigger = _activeSecondaryOutputs.Add(trimmed);
            }
            else
            {
                _activeSecondaryOutputs.Remove(trimmed);
                RemovePendingReconnectForOutputLocked(trimmed, isPrimaryStream: false);
                shouldTrigger = false;
                if (confirmedStopped && _stoppedSecondaryOutputs.Add(trimmed)
                    && _runCts is { IsCancellationRequested: false } run)
                {
                    stopToken = run.Token;
                    primaryActive = _lastPrimaryStreamActive;
                }
            }
        }

        if (shouldTrigger)
        {
            QueueOutputStarted(trimmed, isPrimaryStream: false);
        }

        if (stopToken is { } token)
        {
            DispatchOutputStopped(trimmed, primaryActive, token);
        }
    }

    private void DispatchOutputStopped(string outputName, bool primaryActive, CancellationToken token)
    {
        if (automaticMessages is null || youtube is null || eventBus is null || !client.IsConnected
            || !obsStore.Load().Enabled || IsBlockedByDebugSession(StreamingPlatform.YouTube))
        {
            return;
        }

        var at = (clock ?? TimeProvider.System).GetUtcNow();
        var settings = catalogStore.Load();
        var twitch = ChannelCatalogStore.GetActiveChannel(settings, StreamingPlatform.Twitch);
        var channel = settings.Channels.Find(entry => entry.IsConfigured && entry.Platform == StreamingPlatform.YouTube
            && ObsOutputNames.Matches(entry.ObsOutputName, outputName, isPrimaryStream: false));
        var broadcast = channel is null ? null : youtube.GetActiveBroadcast(channel.Key);
        if (broadcast is not null && !string.Equals(broadcast.ChannelId, channel?.ChannelId, StringComparison.Ordinal))
        {
            broadcast = null;
        }

        var fact = new AutomaticMessageFact(AutomaticMessageTrigger.ObsOutputStopped, at,
            automaticMessages.GetActiveProfile(), channel?.Key, broadcast?.LiveChatId, outputName,
            primaryActive && ObsOutputNames.IsPrimaryStreamAlias(twitch?.ObsOutputName),
            SourceStreamId: broadcast?.VideoId);
        eventBus.ContinueAfterPublish(() => automaticMessages.DispatchAsync(fact, token));
    }

    private void RemovePendingReconnectForOutputLocked(string outputName, bool isPrimaryStream)
    {
        foreach (var pair in _pendingReconnectAfterDisconnect
                     .Where(pair => pair.Value.IsPrimaryStream == isPrimaryStream
                         && string.Equals(pair.Value.OutputName, outputName, StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            _pendingReconnectAfterDisconnect.Remove(pair.Key);
        }
    }

    private void OnPlatformConnectionChanged(PlatformConnectionChanged @event)
    {
        if (@event.Phase is BotLifecyclePhase.Connected or BotLifecyclePhase.Connecting or BotLifecyclePhase.Disconnecting)
        {
            return;
        }

        (string OutputName, bool IsPrimaryStream)? pending = null;
        lock (_stateLock)
        {
            if (_disposed || _runCts is not { IsCancellationRequested: false })
            {
                return;
            }

            if (_pendingReconnectAfterDisconnect.Remove(@event.Platform, out var candidate))
            {
                var stillActive = candidate.IsPrimaryStream
                    ? _lastPrimaryStreamActive
                    : _activeSecondaryOutputs.Contains(candidate.OutputName);
                if (stillActive)
                {
                    pending = candidate;
                }
            }
        }

        if (pending is { } item)
        {
            QueueOutputStarted(item.OutputName, item.IsPrimaryStream);
        }
    }

    private void QueueOutputStarted(string outputName, bool isPrimaryStream)
    {
        lock (_stateLock)
        {
            if (_disposed || _runCts is not { IsCancellationRequested: false } runCts)
            {
                return;
            }

            var token = runCts.Token;
            var previous = _pendingWork;
            _pendingWork = ProcessOutputStartedSerializedAsync(previous, outputName, isPrimaryStream, token);
        }
    }

    private async Task ProcessOutputStartedSerializedAsync(
        Task previous,
        string outputName,
        bool isPrimaryStream,
        CancellationToken cancellationToken)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Предыдущая обработка старта выхода OBS завершилась с ошибкой");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var entered = false;
        try
        {
            await _processGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            await ApplyBindingForOutputAsync(outputName, isPrimaryStream, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Ошибка автопереключения канала по старту выхода OBS «{OutputName}»", outputName);
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _processGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task ApplyBindingForOutputAsync(
        string outputName,
        bool isPrimaryStream,
        CancellationToken cancellationToken)
    {
        var obsSettings = obsStore.Load();
        if (!obsSettings.Enabled)
        {
            return;
        }

        var catalog = catalogStore.Load();
        var matchesByPlatform = new Dictionary<StreamingPlatform, ChannelCatalogEntry>();

        foreach (var entry in catalog.Channels)
        {
            if (!entry.IsConfigured || !ObsOutputNames.Matches(entry.ObsOutputName, outputName, isPrimaryStream))
            {
                continue;
            }

            matchesByPlatform.TryAdd(entry.Platform, entry);
        }

        if (matchesByPlatform.Count == 0)
        {
            return;
        }

        foreach (var (platform, targetChannel) in matchesByPlatform)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsBlockedByDebugSession(platform))
            {
                logger.LogDebug(
                    "Старт выхода OBS «{OutputName}»: площадка {Platform} заблокирована отладочной сессией",
                    outputName,
                    platform);
                continue;
            }

            var activeChannel = catalogStore.GetActiveChannel(platform);
            if (activeChannel?.Key != targetChannel.Key)
            {
                if (switchCoordinator is null)
                {
                    continue;
                }

                var result = await switchCoordinator
                    .SwitchActiveChannelAsync(platform, targetChannel.Key, cancellationToken)
                    .ConfigureAwait(false);

                if (!result.Succeeded)
                {
                    logger.LogWarning(
                        "Старт выхода OBS «{OutputName}»: не удалось переключить {Platform} на «{Channel}» ({Outcome})",
                        outputName,
                        platform,
                        targetChannel.DisplayName,
                        result.Outcome);
                    continue;
                }

                logger.LogInformation(
                    "Старт выхода OBS «{OutputName}»: канал {Platform} переключён на «{Channel}»",
                    outputName,
                    platform,
                    targetChannel.DisplayName);
            }

            if (platform == StreamingPlatform.YouTube && activeChannel?.Key == targetChannel.Key
                && targetChannel.MonitoringEnabled && platformRegistry?.Find(platform) is not { IsEnabled: false })
            {
                youtube?.OnObsOutputStarted(targetChannel.ChannelId);
            }

            if (connectionController is null)
            {
                continue;
            }

            if (platformRegistry?.Find(platform) is { IsEnabled: false })
            {
                continue;
            }

            var phase = connectionController.GetPhase(platform);
            if (phase == BotLifecyclePhase.Disconnecting)
            {
                lock (_stateLock)
                {
                    if (!_disposed)
                    {
                        _pendingReconnectAfterDisconnect[platform] = (outputName, isPrimaryStream);
                    }
                }

                continue;
            }

            if (phase is not (BotLifecyclePhase.Connected or BotLifecyclePhase.Connecting))
            {
                try
                {
                    connectionController.StartConnection(platform);
                    logger.LogInformation(
                        "Старт выхода OBS «{OutputName}»: инициировано подключение {Platform}",
                        outputName,
                        platform);
                }
                catch (InvalidOperationException exception)
                {
                    logger.LogDebug(exception, "Старт выхода OBS «{OutputName}»: подключение {Platform} уже выполняется", outputName, platform);
                }
            }
        }
    }

    private bool IsBlockedByDebugSession(StreamingPlatform platform)
    {
        if (platformRegistry?.Find(platform)?.IsBlockedByDebugSession == true)
        {
            return true;
        }

        return targetChannelProvider?.Current.IsDebugSession == true
            && platform == targetChannelProvider.DebugPlatform;
    }
}

using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming.Switching;
using System.Text.Json;

namespace PoproshaykaBot.Core.Obs;

public sealed class ObsOutputChannelBinder(
    IObsWebSocketClient client,
    ObsIntegrationStore obsStore,
    ChannelCatalogStore catalogStore,
    ILogger<ObsOutputChannelBinder> logger,
    IChannelSwitchCoordinator? switchCoordinator = null,
    IBotConnectionController? connectionController = null,
    IChatPlatformRegistry? platformRegistry = null)
    : IAppLifetimeComponent, IDisposable
{
    private const string StreamStateChangedEvent = "StreamStateChanged";
    private const string OutputStateChangedEvent = "OutputStateChanged";

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _processGate = new(1, 1);
    private readonly HashSet<string> _activeSecondaryOutputs = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _runCts;
    private Task _pendingWork = Task.CompletedTask;
    private bool _lastPrimaryStreamActive;
    private bool _disposed;

    public string Name => "OBS автопереключение канала по выходу";

    public int StartOrder => 13;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancellationTokenSource? oldCts;
        lock (_stateLock)
        {
            oldCts = _runCts;
            _runCts = new CancellationTokenSource();
            _lastPrimaryStreamActive = false;
            _activeSecondaryOutputs.Clear();
        }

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
        Task pending;
        lock (_stateLock)
        {
            runCts = _runCts;
            _runCts = null;
            pending = _pendingWork;
        }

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
        lock (_stateLock)
        {
            runCts = _runCts;
            _runCts = null;
        }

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
        if (string.Equals(e.EventType, StreamStateChangedEvent, StringComparison.Ordinal))
        {
            HandlePrimaryStreamEvent(e);
            return;
        }

        if (ObsMultistreamOutputsClient.TryParseVendorEvent(e, out var vendorEvent) && vendorEvent is not null)
        {
            HandleSecondaryOutputChange(vendorEvent.OutputName, vendorEvent.Kind == ObsSecondaryOutputEventKind.Started);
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
        HandleSecondaryOutputChange(normalizedName, activeElement.GetBoolean());
    }

    private void HandleSecondaryOutputChange(string outputName, bool started)
    {
        if (string.IsNullOrWhiteSpace(outputName))
        {
            return;
        }

        var trimmed = outputName.Trim();
        bool shouldTrigger;
        lock (_stateLock)
        {
            if (started)
            {
                shouldTrigger = _activeSecondaryOutputs.Add(trimmed);
            }
            else
            {
                _activeSecondaryOutputs.Remove(trimmed);
                shouldTrigger = false;
            }
        }

        if (shouldTrigger)
        {
            QueueOutputStarted(trimmed, isPrimaryStream: false);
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

        await _processGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ApplyBindingForOutputAsync(outputName, isPrimaryStream, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Ошибка автопереключения канала по старту выхода OBS «{OutputName}»", outputName);
        }
        finally
        {
            _processGate.Release();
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

            if (connectionController is null)
            {
                continue;
            }

            if (platformRegistry?.Find(platform) is { IsEnabled: false })
            {
                continue;
            }

            var phase = connectionController.GetPhase(platform);
            if (phase is not (BotLifecyclePhase.Connected or BotLifecyclePhase.Connecting or BotLifecyclePhase.Disconnecting))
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
}

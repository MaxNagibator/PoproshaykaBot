using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Broadcasting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.Chat;

namespace PoproshaykaBot.Core.Broadcast;

public sealed record BroadcastPlatformDelivery(
    ChatEnqueueResult EnqueueResult, bool AwaitingConfirmation, ChatAccountSendResult? Delivery = null);

public sealed class BroadcastScheduler(
    IBroadcastMessenger messenger,
    IBroadcastPlatformTargetsProvider platformTargetsProvider,
    SettingsManager settingsManager,
    IEventBus eventBus,
    TimeProvider timeProvider,
    ILogger<BroadcastScheduler> logger,
    BroadcastProfilesStore? profilesStore = null)
    : IBroadcastScheduler, IAsyncDisposable
{
    public const int MaximumIntervalMinutes = (int)((uint.MaxValue - 1) / 60_000);

    private sealed class Slot(ScheduledBroadcastMessage message, int minutes, DateTime next)
    {
        public ScheduledBroadcastMessage Message { get; set; } = message;
        public int Minutes { get; } = minutes;
        public DateTime Next { get; set; } = next;
        public ITimer? Timer { get; set; }
    }

    private readonly Lock _stateLock = new();
    private readonly Dictionary<Guid, Slot> _slots = [];
    private readonly Dictionary<Guid, int> _sentPerBroadcast = [];
    private readonly Dictionary<Guid, Dictionary<StreamingPlatform, BroadcastPlatformDelivery>> _deliveries = [];
    private Guid? _lastDispatchId;
    private int _sentMessagesCount;
    private DateTimeOffset? _lastBroadcastAt;
    private string? _lastError;
    private string? _channel;
    private bool _disposed;

    public bool IsActive { get { lock (_stateLock) return _channel is not null; } }
    public int SentMessagesCount => Volatile.Read(ref _sentMessagesCount);
    public int QueuedDispatchCount => SentMessagesCount;
    public DateTime? NextBroadcastTime => GetNextBroadcastTime(null);

    public DateTime? GetNextBroadcastTime(Guid? id)
    {
        lock (_stateLock)
        {
            var active = ActiveProfileId();
            return _slots.Values.Where(slot => (id == null || slot.Message.Id == id) && slot.Message.MatchesProfile(active))
                .Select(slot => (DateTime?)slot.Next).Min();
        }
    }

    public bool CanSend(Guid id)
    {
        lock (_stateLock) return _slots.TryGetValue(id, out var slot) && slot.Message.MatchesProfile(ActiveProfileId());
    }

    public int EligibleCount
    {
        get
        {
            lock (_stateLock)
            {
                var active = ActiveProfileId();
                return _slots.Values.Count(slot => slot.Message.MatchesProfile(active));
            }
        }
    }

    public IReadOnlyDictionary<StreamingPlatform, BroadcastPlatformDelivery> GetLastDispatch(Guid? id = null)
    {
        lock (_stateLock)
        {
            return (id ?? _lastDispatchId) is { } key && _deliveries.TryGetValue(key, out var values)
                ? new Dictionary<StreamingPlatform, BroadcastPlatformDelivery>(values) : new Dictionary<StreamingPlatform, BroadcastPlatformDelivery>();
        }
    }

    public TimeSpan Interval
    {
        get
        {
            lock (_stateLock) return TimeSpan.FromMinutes(_slots.Values.Select(slot => slot.Minutes).DefaultIfEmpty(15).Min());
        }
    }

    public DateTimeOffset? LastBroadcastAt
    {
        get
        {
            lock (_stateLock)
            {
                return _lastBroadcastAt;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_stateLock)
            {
                return _lastError;
            }
        }
    }

    public void Start(string channel)
    {
        logger.LogDebug("Попытка запуска планировщика рассылки для канала {Channel}", channel);

        if (string.IsNullOrWhiteSpace(channel))
        {
            logger.LogWarning("Запуск отменен: имя канала не задано или состоит из пробелов");
            return;
        }

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ClearSession();
            _channel = channel;
            _lastError = null;
            SynchronizeSlots();
            logger.LogInformation("Рассылка запущена для канала {Channel}. Активных сообщений: {BroadcastCount}", channel, _slots.Count);
        }
        PublishStateChanged();
    }

    public void RefreshSchedule()
    {
        lock (_stateLock)
        {
            if (_channel == null) return;
            SynchronizeSlots();
        }
        PublishStateChanged();
    }

    private void SynchronizeSlots()
    {
        var rules = settingsManager.Current.Twitch.AutoBroadcast.Broadcasts;
        var enabled = rules.Where(rule => rule.CanSchedule).Select(rule => rule.Id).ToHashSet();
        foreach (var id in _slots.Keys.Where(id => !enabled.Contains(id)).ToArray())
        {
            _slots[id].Timer?.Dispose();
            _slots.Remove(id);
        }
        foreach (var rule in rules.Where(rule => rule.CanSchedule))
        {
            var minutes = Math.Clamp(rule.IntervalMinutes, 1, MaximumIntervalMinutes);
            if (_slots.TryGetValue(rule.Id, out var old))
            {
                if (old.Minutes == minutes)
                {
                    old.Message = rule;
                    continue;
                }
                old.Timer?.Dispose();
            }
            var interval = TimeSpan.FromMinutes(minutes);
            var slot = new Slot(rule, minutes, timeProvider.GetLocalNow().DateTime + interval);
            _slots[rule.Id] = slot;
            slot.Timer = timeProvider.CreateTimer(_ => Tick(slot), null, interval, Timeout.InfiniteTimeSpan);
        }
        var ids = rules.Select(rule => rule.Id).ToHashSet();
        foreach (var id in _deliveries.Keys.Where(id => !ids.Contains(id)).ToArray()) _deliveries.Remove(id);
        foreach (var id in _sentPerBroadcast.Keys.Where(id => !ids.Contains(id)).ToArray()) _sentPerBroadcast.Remove(id);
    }

    private void ClearSession()
    {
        foreach (var slot in _slots.Values) slot.Timer?.Dispose();
        _slots.Clear();
        _sentPerBroadcast.Clear();
        _sentMessagesCount = 0;
        _channel = null;
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            if (_channel == null) return;
            ClearSession();
            logger.LogDebug("Фоновый цикл рассылки штатно остановлен");
        }
        PublishStateChanged();
    }

    public Task ManualSendAsync() => SendNowAsync(null);
    public Task ManualSendAsync(Guid broadcastId) => SendNowAsync(broadcastId);

    private Task SendNowAsync(Guid? id)
    {
        lock (_stateLock)
        {
            foreach (var slot in _slots.Values.Where(s => id == null || s.Message.Id == id).ToArray())
            {
                Attempt(slot, true);
            }
        }
        PublishStateChanged();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateLock) _disposed = true;
        Stop();
        return ValueTask.CompletedTask;
    }

    private void Tick(Slot slot)
    {
        lock (_stateLock)
        {
            if (!IsCurrent(slot)) return;
            Attempt(slot, false);
            if (!IsCurrent(slot)) return;
            var period = TimeSpan.FromMinutes(slot.Minutes);
            slot.Next = timeProvider.GetLocalNow().DateTime + period;
            slot.Timer?.Change(period, Timeout.InfiniteTimeSpan);
        }
        PublishStateChanged();
    }

    private bool IsCurrent(Slot slot) => _slots.GetValueOrDefault(slot.Message.Id) == slot;
    private Guid? ActiveProfileId()
    {
        var profiles = profilesStore?.Load();
        return profiles?.LastAppliedProfileId is { } id && profiles.Profiles.Exists(profile => profile.Id == id) ? id : null;
    }

    private void Attempt(Slot slot, bool manual)
    {
        if (!IsCurrent(slot) || _channel is not { } channel) return;
        var broadcast = slot.Message;
        try
        {
            if (!broadcast.MatchesProfile(ActiveProfileId())) return;
            var number = _sentPerBroadcast.GetValueOrDefault(broadcast.Id) + 1;
            var targetPlatforms = platformTargetsProvider.GetTargetPlatforms();
            var target = CommandResponseTarget.Chat;
            if (broadcast.ShowInOverlay)
            {
                target |= CommandResponseTarget.Overlay;
            }
            var mark = new CommandResponseMark($"broadcast:{broadcast.Id:N}", target).WithImage(broadcast.OverlayImageId);
            var sendResult = messenger.SendTracked(
                platform => GetMessage(broadcast, number, platform),
                targetPlatforms,
                ChatSendCategory.ScheduledBroadcast,
                mark);

            if (!IsCurrent(slot)) return;
            var dispatch = sendResult.PerPlatform.ToDictionary(entry => entry.Key, entry =>
                new BroadcastPlatformDelivery(entry.Value, sendResult.Deliveries?.ContainsKey(entry.Key) == true));
            _lastDispatchId = broadcast.Id;
            _deliveries[broadcast.Id] = dispatch;
            if (sendResult.AnyQueued)
            {
                _sentPerBroadcast[broadcast.Id] = number;
                _sentMessagesCount++;
                _lastBroadcastAt = timeProvider.GetUtcNow();
            }
            if (sendResult.Deliveries is { } deliveries)
            {
                foreach (var (platform, delivery) in deliveries)
                    _ = ObserveDeliveryAsync(broadcast.Id, dispatch, platform, delivery);
            }

            if (!sendResult.AnyQueued)
            {
                var refusal = sendResult.FirstRefusalOr(ChatEnqueueResult.NotConnected);

                if (refusal is ChatEnqueueResult.EmptyMessage)
                {
                    if (manual)
                    {
                        logger.LogWarning("Ручная отправка отменена: провайдер вернул пустое сообщение");
                    }
                    else
                    {
                        logger.LogWarning("Запланированная отправка пропущена: провайдер вернул пустое сообщение");
                    }
                }
                else
                {
                    if (manual)
                    {
                        logger.LogDebug("Ручная отправка в канал {Channel} не состоялась: {Reason}", channel, ChatEnqueueResults.DescribeRefusal(refusal));
                    }
                    else
                    {
                        logger.LogDebug("Запланированное сообщение в канал {Channel} не отправлено: {Reason}", channel, ChatEnqueueResults.DescribeRefusal(refusal));
                    }
                }

                return;
            }

            if (manual)
            {
                logger.LogInformation("Ручная рассылка для канала {Channel} принята в очередь. Номер рассылки: {BroadcastNumber}", channel, number);
            }
            else
            {
                logger.LogInformation("Плановая рассылка для канала {Channel} принята в очередь. Номер рассылки: {BroadcastNumber}", channel, number);
            }

        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            logger.LogError(exception, "Не удалось отправить рассылку {BroadcastName}", broadcast.Name);
        }
    }

    private async Task ObserveDeliveryAsync(Guid id, Dictionary<StreamingPlatform, BroadcastPlatformDelivery> dispatch, StreamingPlatform platform, Task<ChatAccountSendResult> delivery)
    {
        ChatAccountSendResult outcome;
        try
        {
            outcome = await delivery.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Не получен результат рассылки для {Platform}", platform);
            outcome = new(ChatEnqueueResult.Queued, ChatDeliveryStatus.Unconfirmed);
        }

        lock (_stateLock)
        {
            if (_deliveries.GetValueOrDefault(id) != dispatch || !dispatch.TryGetValue(platform, out var queued))
            {
                return;
            }

            dispatch[platform] = queued with { AwaitingConfirmation = false, Delivery = outcome };
        }

        PublishStateChanged();
    }

    private static string GetMessage(ScheduledBroadcastMessage broadcast, int counter, IChatPlatform platform)
    {
        var info = platform.StreamStatus.GetSnapshot().Stream;

        return MessageTemplate.For(broadcast.MessageTemplate)
            .With("counter", counter.ToString())
            .With("title", info?.Title)
            .With("game", info?.GameName)
            .With("viewers", info?.ViewerCount.ToString())
            .Render();
    }

    private void PublishStateChanged()
    {
        string? channel;
        DateTime? nextBroadcast;
        var sentMessages = Volatile.Read(ref _sentMessagesCount);

        lock (_stateLock)
        {
            channel = _channel;
            nextBroadcast = NextBroadcastTime;
        }

        _ = eventBus.PublishAsync(new BroadcastSchedulerStateChanged(IsActive, channel, sentMessages, nextBroadcast), CancellationToken.None);
    }
}

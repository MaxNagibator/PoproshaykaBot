using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.EventSub;
using PoproshaykaBot.Core.Twitch.Helix;

namespace PoproshaykaBot.Core.Twitch.Chat;

public sealed class ChatIngestionService(
    [FromKeyedServices(TwitchEndpoints.EventSubBotSession)]
    ITwitchEventSubClient eventSubClient,
    [FromKeyedServices(TwitchEndpoints.HelixBotClient)]
    ITwitchHelixClient helix,
    IBroadcasterIdProvider broadcasterIdProvider,
    IBotUserIdProvider botUserIdProvider,
    SettingsManager settingsManager,
    IEventBus eventBus,
    TimeProvider timeProvider,
    ILogger<ChatIngestionService> logger,
    PlatformChannelRegistry? channelRegistry = null,
    [FromKeyedServices(TwitchEndpoints.EventSubBotSession)] EventSubConnectionHost? connectionHost = null)
    : IHostedComponent
{
    private const string ChatMessageSubscriptionType = "channel.chat.message";

    private readonly Lock _joinLock = new();
    private readonly EventSubSubscriptionRetry _retry = new(helix, eventSubClient, timeProvider, logger);
    private bool _subscribed;
    private long _generation;
    private bool _joinFailed;
    private ChatOrigin? _origin;
    private IReadOnlyList<string> _subscriptionIds = [];
    private long _joinedAtUtcTicks;
    private long _lastMessageAtUtcTicks;

    public string Name => "Чтение сообщений чата (EventSub)";

    public int StartOrder => 250;

    public bool IsJoined => Interlocked.Read(ref _joinedAtUtcTicks) != 0;

    public DateTimeOffset? JoinedAt => ToTimestamp(Interlocked.Read(ref _joinedAtUtcTicks));

    public DateTimeOffset? LastMessageAt => ToTimestamp(Interlocked.Read(ref _lastMessageAtUtcTicks));

    public ChatConnectionStatus CaptureChatStatus(BotLifecyclePhase phase, string? channel)
    {
        DateTimeOffset? joinedAt;
        bool joinFailed;
        lock (_joinLock)
        {
            joinedAt = JoinedAt;
            joinFailed = _joinFailed;
        }

        var chatIssue = phase == BotLifecyclePhase.Connected && joinFailed ? ChatReadIssue.SubscriptionFailed : ChatReadIssue.None;
        var state = ChatConnectionStatus.InactiveState(phase) ?? (connectionHost?.CurrentStatus switch
        {
            StreamMonitoringStatus.Failed => ConnectionState.Failed,
            _ when joinedAt.HasValue => ConnectionState.Connected,
            StreamMonitoringStatus.Reconnecting => ConnectionState.Reconnecting,
            _ when joinFailed => ConnectionState.Failed,
            _ => ConnectionState.Connecting,
        });

        return new(state, channel, joinedAt, LastMessageAt, chatIssue);
    }

    public Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (_subscribed)
        {
            return Task.CompletedTask;
        }

        eventSubClient.OnSessionWelcome += HandleSessionWelcomeAsync;
        eventSubClient.OnNotification += HandleNotificationAsync;
        eventSubClient.OnSessionReconnect += HandleSessionReconnectAsync;
        eventSubClient.OnDisconnected += HandleDisconnectedAsync;
        eventSubClient.OnRevocation += HandleRevocationAsync;
        _subscribed = true;

        logger.LogInformation("ChatIngestionService: подписка на EventSub установлена");

        if (eventSubClient.SessionId is { } sessionId)
        {
            return HandleSessionWelcomeAsync(new(sessionId, null), cancellationToken);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (!_subscribed)
        {
            return;
        }

        eventSubClient.OnSessionWelcome -= HandleSessionWelcomeAsync;
        eventSubClient.OnNotification -= HandleNotificationAsync;
        eventSubClient.OnSessionReconnect -= HandleSessionReconnectAsync;
        eventSubClient.OnDisconnected -= HandleDisconnectedAsync;
        eventSubClient.OnRevocation -= HandleRevocationAsync;
        _subscribed = false;

        lock (_joinLock)
        {
            _origin?.Close();
        }

        logger.LogInformation("ChatIngestionService: отписка от EventSub");

        await _retry.CancelAndDrainAsync(cancellationToken);
        await MarkLeftAsync(out _, out var subscriptionIds, out _);

        await EventSubSubscriptions.DeleteAsync(helix, ChatMessageSubscriptionType, subscriptionIds, logger, cancellationToken);
    }

    public async Task RetargetChannelAsync(ChannelKey channel, string? botContextId, CancellationToken cancellationToken)
    {
        if (channel.Platform != StreamingPlatform.Twitch || string.IsNullOrWhiteSpace(channel.ChannelId))
        {
            return;
        }

        await _retry.CancelAndDrainAsync(cancellationToken).ConfigureAwait(false);
        await MarkLeftAsync(out var generation, out var previousSubscriptionIds, out _).ConfigureAwait(false);
        await EventSubSubscriptions.DeleteAsync(helix, ChatMessageSubscriptionType, previousSubscriptionIds, logger, cancellationToken).ConfigureAwait(false);

        if (eventSubClient.SessionId is { Length: > 0 } sessionId)
        {
            using var _ = PlatformAuthRequestOptions.UseContext(botContextId);
            await SubscribeCoreAsync(generation, sessionId, throwOnFailure: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private static DateTimeOffset? ToTimestamp(long utcTicks)
    {
        return utcTicks == 0 ? null : new DateTimeOffset(utcTicks, TimeSpan.Zero);
    }

    private async Task HandleSessionWelcomeAsync(EventSubSessionWelcomeArgs args, CancellationToken ct)
    {
        logger.LogInformation("ChatIngestionService: EventSub сессия открыта ({SessionId}), регистрируем channel.chat.message", args.SessionId);

        await MarkLeftAsync(out var generation, out _, out _);
        await SubscribeCoreAsync(generation, args.SessionId, throwOnFailure: false, ct);
    }

    private async Task SubscribeCoreAsync(long generation, string sessionId, bool throwOnFailure, CancellationToken ct)
    {
        try
        {
            var botContextId = channelRegistry?.GetBinding(StreamingPlatform.Twitch)?.BotContextId;
            using var _ = PlatformAuthRequestOptions.UseContext(botContextId);
            var settings = settingsManager.Current.Twitch;

            var broadcasterId = await broadcasterIdProvider.GetAsync(ct);
            if (string.IsNullOrEmpty(broadcasterId))
            {
                logger.LogError("ChatIngestionService: не удалось получить broadcaster id для канала '{Channel}'", settings.Channel);
                if (throwOnFailure)
                {
                    throw new InvalidOperationException("Не удалось определить идентификатор целевого канала Twitch для подписки на чат.");
                }

                return;
            }

            var botId = await botUserIdProvider.GetAsync(ct);
            if (string.IsNullOrEmpty(botId))
            {
                logger.LogError("ChatIngestionService: не удалось получить user id бота через токен");
                if (throwOnFailure)
                {
                    throw new InvalidOperationException("Не удалось получить идентификатор бота Twitch для подписки на чат.");
                }

                return;
            }

            var delays = new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) };
            Exception? lastError = null;

            var condition = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["broadcaster_user_id"] = broadcasterId,
                ["user_id"] = botId,
            };

            for (var attempt = 0; attempt < delays.Length; attempt++)
            {
                if (delays[attempt] > TimeSpan.Zero)
                {
                    await Task.Delay(delays[attempt], ct);
                }

                try
                {
                    var result = await _retry.CreateAsync(ChatMessageSubscriptionType,
                        "1",
                        condition,
                        sessionId,
                        async retried => await JoinAsync(generation, broadcasterId, retried),
                        ct);

                    if (!result.IsSubscribed || !await JoinAsync(generation, broadcasterId, result))
                    {
                        if (throwOnFailure)
                        {
                            throw new InvalidOperationException("Подписка на чат целевого канала Twitch не подтверждена.");
                        }

                        return;
                    }

                    if (result.Outcome == EventSubSubscribeOutcome.Reused)
                    {
                        logger.LogInformation("ChatIngestionService: подписка channel.chat.message {SubscriptionIds} уже существует для текущей EventSub-сессии – переиспользуем (broadcaster={BroadcasterId}, bot={BotId})",
                            result.SubscriptionIds, broadcasterId, botId);
                    }
                    else
                    {
                        logger.LogInformation("ChatIngestionService: подписка channel.chat.message создана (broadcaster={BroadcasterId}, bot={BotId}, попытка {Attempt})",
                            broadcasterId, botId, attempt + 1);
                    }

                    return;
                }
                catch (Exception ex) when (attempt < delays.Length - 1)
                {
                    lastError = ex;
                    logger.LogWarning(ex, "ChatIngestionService: попытка {Attempt}/{Max} создать подписку channel.chat.message не удалась", attempt + 1, delays.Length);
                }
            }

            logger.LogError(lastError, "ChatIngestionService: не удалось подписаться на чат Twitch – все {Max} попытки создать подписку channel.chat.message провалились", delays.Length);
            if (throwOnFailure)
            {
                throw lastError ?? new InvalidOperationException("Не удалось подписаться на чат целевого канала Twitch.");
            }
        }
        catch (Exception ex)
        {
            if (throwOnFailure)
            {
                throw;
            }

            logger.LogError(ex, "ChatIngestionService: ошибка создания EventSub подписки channel.chat.message");
        }
        finally
        {
            bool failed;
            lock (_joinLock)
            {
                failed = generation == _generation && _origin is null && !ct.IsCancellationRequested;
                if (failed)
                {
                    _joinFailed = true;
                }
            }

            if (failed)
            {
                await eventBus.PublishAsync(
                    new PlatformChatStatusChanged(StreamingPlatform.Twitch, ConnectionState.Failed, ChatReadIssue.SubscriptionFailed),
                    ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleNotificationAsync(EventSubNotificationArgs args, CancellationToken ct)
    {
        if (!string.Equals(args.SubscriptionType, "channel.chat.message", StringComparison.Ordinal))
        {
            return;
        }

        ChatOrigin? origin;

        lock (_joinLock)
        {
            origin = _origin;
            if (origin is null || (args.SubscriptionId is { } subscriptionId
                && !_subscriptionIds.Contains(subscriptionId, StringComparer.Ordinal)))
            {
                return;
            }
        }

        try
        {
            var botContextId = channelRegistry?.GetBinding(StreamingPlatform.Twitch)?.BotContextId;
            using var _ = PlatformAuthRequestOptions.UseContext(botContextId);
            var botId = await botUserIdProvider.GetAsync(ct);
            var chatMessage = EventSubChatMessageMapper.Map(args.Payload, botId);
            if (!origin.IsCurrent || !string.Equals(chatMessage.ChannelId, origin.Channel.ChannelId, StringComparison.Ordinal))
            {
                return;
            }

            Interlocked.Exchange(ref _lastMessageAtUtcTicks, timeProvider.GetUtcNow().UtcTicks);
            var timestamp = new DateTimeOffset(args.MessageTimestamp, TimeSpan.Zero);
            await eventBus.PublishAsync(new RawChatMessageReceived(chatMessage with { Origin = origin }, timestamp), ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ChatIngestionService: ошибка обработки channel.chat.message");
        }
    }

    private Task HandleSessionReconnectAsync(EventSubReconnectArgs args, CancellationToken ct)
    {
        _retry.MigrateSession(args.OldSessionId, args.NewSessionId);
        return Task.CompletedTask;
    }

    private async Task HandleDisconnectedAsync(EventSubDisconnectedArgs args, CancellationToken ct)
    {
        await MarkLeftAsync(out _, out _, out var channelId).ConfigureAwait(false);
        if (channelId is not null)
        {
            await eventBus.PublishAsync(
                new ChatReadingGapDetected(StreamingPlatform.Twitch, channelId, channelId, timeProvider.GetUtcNow(), channelId),
                ct).ConfigureAwait(false);
        }
    }

    private async Task HandleRevocationAsync(EventSubRevocationArgs args, CancellationToken ct)
    {
        if (!string.Equals(args.SubscriptionType, ChatMessageSubscriptionType, StringComparison.Ordinal))
        {
            return;
        }

        lock (_joinLock)
        {
            if (_subscriptionIds.Count > 0 && !_subscriptionIds.Contains(args.SubscriptionId, StringComparer.Ordinal))
            {
                logger.LogInformation("ChatIngestionService: отзыв подписки channel.chat.message {SubscriptionId} не относится к текущей {SubscriptionIds} – пропускаем",
                    args.SubscriptionId, _subscriptionIds);

                return;
            }
        }

        logger.LogWarning("ChatIngestionService: Twitch отозвал подписку channel.chat.message ({Status}) – пересоздаём", args.Status);

        await MarkLeftAsync(out var generation, out _, out _);

        if (eventSubClient.SessionId is not { Length: > 0 } sessionId)
        {
            logger.LogError("ChatIngestionService: подписка channel.chat.message отозвана, нет активной сессии для восстановления – сообщения чата не приходят");
            return;
        }

        await SubscribeCoreAsync(generation, sessionId, throwOnFailure: false, ct);
    }

    private async Task<bool> JoinAsync(long generation, string broadcasterId, EventSubSubscribeResult result)
    {
        await MarkJoinedAsync(generation, broadcasterId, result.SubscriptionIds, out var current);

        if (current)
        {
            return true;
        }

        bool held;

        lock (_joinLock)
        {
            held = result.SubscriptionIds.Any(x => _subscriptionIds.Contains(x, StringComparer.Ordinal));
        }

        if (held)
        {
            logger.LogInformation("ChatIngestionService: подписка channel.chat.message {SubscriptionIds} переиспользована устаревшим запросом – её держит текущий, не удаляем",
                result.SubscriptionIds);

            return false;
        }

        logger.LogInformation("ChatIngestionService: подписка channel.chat.message {SubscriptionIds} получена, когда приём чата уже остановлен – удаляем",
            result.SubscriptionIds);

        await EventSubSubscriptions.DeleteDetachedAsync(helix, ChatMessageSubscriptionType, result.SubscriptionIds, logger);
        return false;
    }

    private Task MarkJoinedAsync(long generation, string broadcasterId, IReadOnlyList<string> subscriptionIds, out bool current)
    {
        var now = timeProvider.GetUtcNow();

        lock (_joinLock)
        {
            current = generation == _generation;
            if (!current)
            {
                return Task.CompletedTask;
            }

            _subscriptionIds = subscriptionIds;
            _joinFailed = false;
            _origin ??= new(new(StreamingPlatform.Twitch, broadcasterId), broadcasterId);

            if (Interlocked.Exchange(ref _joinedAtUtcTicks, now.UtcTicks) != 0)
            {
                return Task.CompletedTask;
            }
        }

        return eventBus.PublishAsync(new ChatIngestionStarted(StreamingPlatform.Twitch, now, broadcasterId), CancellationToken.None);
    }

    private Task MarkLeftAsync(out long generation, out IReadOnlyList<string> subscriptionIds, out string? leftChannelId)
    {
        long previous;

        lock (_joinLock)
        {
            generation = ++_generation;
            _joinFailed = false;
            subscriptionIds = _subscriptionIds;
            _subscriptionIds = [];
            leftChannelId = _origin?.Channel.ChannelId;
            _origin?.Close();
            _origin = null;
            previous = Interlocked.Exchange(ref _joinedAtUtcTicks, 0);
        }

        _retry.Cancel();

        return previous != 0
            ? eventBus.PublishAsync(new ChatIngestionStopped(StreamingPlatform.Twitch, timeProvider.GetUtcNow(), leftChannelId), CancellationToken.None)
            : Task.CompletedTask;
    }
}

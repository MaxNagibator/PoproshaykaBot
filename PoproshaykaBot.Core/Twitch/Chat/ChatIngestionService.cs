using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.History;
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
using System.Text.Json;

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
    [FromKeyedServices(TwitchEndpoints.EventSubBotSession)] EventSubConnectionHost? connectionHost = null,
    ChatDecorationsProvider? decorations = null)
    : IHostedComponent
{
    private const string ChatMessageSubscriptionType = "channel.chat.message";
    private const string ChatMessageDeleteSubscriptionType = "channel.chat.message_delete";
    private const string ChatClearUserSubscriptionType = "channel.chat.clear_user_messages";
    private const string ChatClearSubscriptionType = "channel.chat.clear";
    private const string ChatNoticeSubscriptionType = "channel.chat.notification";

    private static readonly string[] AdditionalChatSubscriptionTypes =
        [ChatMessageDeleteSubscriptionType, ChatClearUserSubscriptionType, ChatClearSubscriptionType, ChatNoticeSubscriptionType];

    private readonly Lock _joinLock = new();
    private readonly EventSubSubscriptionRetry _retry = new(helix, eventSubClient, timeProvider, logger);
    private readonly EventSubSubscriptionLedger _moderationSubscriptions = new(helix, logger);
    private bool _subscribed;
    private long _generation;
    private bool _joinFailed;
    private ChatOrigin? _origin;
    private IReadOnlyList<string> _subscriptionIds = [];
    private long _joinedAtUtcTicks;
    private long _lastMessageAtUtcTicks;
    private DateTimeOffset? _lastGapStartedAt;
    private DateTimeOffset? _lastSubscriptionRestoredAt;

    public string Name => "Чтение сообщений чата (EventSub)";

    public int StartOrder => 250;

    public bool IsJoined => Interlocked.Read(ref _joinedAtUtcTicks) != 0;

    public DateTimeOffset? JoinedAt => ToTimestamp(Interlocked.Read(ref _joinedAtUtcTicks));

    public DateTimeOffset? LastMessageAt => ToTimestamp(Interlocked.Read(ref _lastMessageAtUtcTicks));

    public ChatConnectionStatus CaptureChatStatus(BotLifecyclePhase phase, string? channel)
    {
        DateTimeOffset? joinedAt;
        DateTimeOffset? gapStartedAt;
        DateTimeOffset? restoredAt;
        bool joinFailed;
        lock (_joinLock)
        {
            joinedAt = JoinedAt;
            joinFailed = _joinFailed;
            gapStartedAt = _lastGapStartedAt;
            restoredAt = _lastSubscriptionRestoredAt;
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

        return new(state, channel, joinedAt, LastMessageAt, chatIssue, gapStartedAt, restoredAt);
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
        await MarkLeftAsync(out _, out var subscriptionIds, out _, trackGap: false);

        await EventSubSubscriptions.DeleteAsync(helix, ChatMessageSubscriptionType, subscriptionIds, logger, cancellationToken);
        await _moderationSubscriptions.CloseAsync(cancellationToken);
    }

    public async Task RetargetChannelAsync(ChannelKey channel, string? botContextId, CancellationToken cancellationToken)
    {
        if (channel.Platform != StreamingPlatform.Twitch || string.IsNullOrWhiteSpace(channel.ChannelId))
        {
            return;
        }

        await _retry.CancelAndDrainAsync(cancellationToken).ConfigureAwait(false);
        await MarkLeftAsync(out var generation, out var previousSubscriptionIds, out _, trackGap: false).ConfigureAwait(false);
        var moderationTransition = BeginModerationSessionAsync(generation, cancellationToken);
        await EventSubSubscriptions.DeleteAsync(helix, ChatMessageSubscriptionType, previousSubscriptionIds, logger, cancellationToken).ConfigureAwait(false);
        var moderationGeneration = await moderationTransition.ConfigureAwait(false);

        if (moderationGeneration is { } moderation && eventSubClient.SessionId is { Length: > 0 } sessionId)
        {
            using var _ = PlatformAuthRequestOptions.UseContext(botContextId);
            if (decorations is not null)
            {
                try
                {
                    await decorations.LoadChannelAsync(channel.ChannelId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Не удалось загрузить оформление чата Twitch для канала {ChannelId}", channel.ChannelId);
                }
            }

            await SubscribeCoreAsync(generation, moderation, sessionId, throwOnFailure: true, cancellationToken).ConfigureAwait(false);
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
        if (await BeginModerationSessionAsync(generation, ct).ConfigureAwait(false) is { } moderationGeneration)
        {
            await SubscribeCoreAsync(generation, moderationGeneration, args.SessionId, throwOnFailure: false, ct);
        }
    }

    private async Task<long?> BeginModerationSessionAsync(long generation, CancellationToken ct)
    {
        Task<long> transition;
        lock (_joinLock)
        {
            if (generation != _generation)
            {
                return null;
            }

            transition = _moderationSubscriptions.BeginSessionAsync(ct);
        }

        return await transition.ConfigureAwait(false);
    }

    private async Task SubscribeCoreAsync(long generation, long moderationGeneration, string sessionId, bool throwOnFailure, CancellationToken ct)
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
                        async retried => { await JoinWithModerationAsync(retried).ConfigureAwait(false); },
                        ct);

                    if (!result.IsSubscribed || !await JoinWithModerationAsync(result))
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

            async Task<bool> JoinWithModerationAsync(EventSubSubscribeResult result)
            {
                if (!await JoinAsync(generation, broadcasterId, result).ConfigureAwait(false))
                {
                    return false;
                }

                await Task.WhenAll(AdditionalChatSubscriptionTypes.Select(type =>
                    SubscribeModerationAsync(moderationGeneration, type, condition, sessionId, ct))).ConfigureAwait(false);
                return true;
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
        if (AdditionalChatSubscriptionTypes.Contains(args.SubscriptionType, StringComparer.Ordinal))
        {
            await HandleAdditionalChatNotificationAsync(args, ct).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(args.SubscriptionType, ChatMessageSubscriptionType, StringComparison.Ordinal))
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

    private async Task SubscribeModerationAsync(long generation, string type, IReadOnlyDictionary<string, string> condition,
        string sessionId, CancellationToken ct)
    {
        try
        {
            var result = await _retry.CreateAsync(type, "1", condition, sessionId,
                async retried => await _moderationSubscriptions.RecordAsync(generation, type, retried).ConfigureAwait(false),
                ct).ConfigureAwait(false);
            await _moderationSubscriptions.RecordAsync(generation, type, result).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "ChatIngestionService: не удалось подписаться на событие чата Twitch {Type}", type);
        }
    }

    private Task HandleAdditionalChatNotificationAsync(EventSubNotificationArgs args, CancellationToken ct)
    {
        ChatOrigin? origin;
        lock (_joinLock)
        {
            origin = _origin;
        }

        if (args.Payload.ValueKind != JsonValueKind.Object || !args.Payload.TryGetProperty("event", out var payload))
        {
            return Task.CompletedTask;
        }

        var channelId = ReadString(payload, "broadcaster_user_id");
        if (origin is null || !origin.IsCurrent || args.SubscriptionId is not { Length: > 0 } subscriptionId
            || !_moderationSubscriptions.Holds(args.SubscriptionType, subscriptionId)
            || !string.Equals(channelId, origin.Channel.ChannelId, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        var cutoff = new DateTimeOffset(args.MessageTimestamp, TimeSpan.Zero);
        if (args.SubscriptionType == ChatNoticeSubscriptionType)
        {
            return EventSubChatMessageMapper.MapNotice(args.Payload, payload) is { } notice
                ? eventBus.PublishAsync(new RawChatMessageReceived(notice with { Origin = origin }, cutoff), ct)
                : Task.CompletedTask;
        }

        var action = args.SubscriptionType switch
        {
            ChatMessageDeleteSubscriptionType when ReadString(payload, "message_id") is { } messageId
                => new ChatModerationAction(ChatModerationActionKind.MessageDeleted, messageId, null, cutoff),
            ChatClearUserSubscriptionType when ReadString(payload, "target_user_id") is { } userId
                => new ChatModerationAction(ChatModerationActionKind.AuthorMessagesDeleted, null, userId, cutoff),
            ChatClearSubscriptionType => new ChatModerationAction(ChatModerationActionKind.ChatCleared, null, null, cutoff),
            _ => null,
        };

        if (action is null || !origin.IsCurrent)
        {
            return Task.CompletedTask;
        }

        var channelName = ReadString(payload, "broadcaster_user_login") ?? origin.Channel.ChannelId;
        return eventBus.PublishAsync(
            new RawChatModerationReceived(ChatHistoryScope.ForTwitch(origin.Channel.ChannelId, channelName), action), ct);
    }

    private static string? ReadString(JsonElement payload, string key) =>
        payload.ValueKind == JsonValueKind.Object
        && payload.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } text
        && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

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
        if (AdditionalChatSubscriptionTypes.Contains(args.SubscriptionType, StringComparer.Ordinal))
        {
            await RestoreModerationSubscriptionAsync(args, ct).ConfigureAwait(false);
            return;
        }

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

        if (await BeginModerationSessionAsync(generation, ct).ConfigureAwait(false) is { } moderationGeneration)
        {
            await SubscribeCoreAsync(generation, moderationGeneration, sessionId, throwOnFailure: false, ct);
        }
    }

    private async Task RestoreModerationSubscriptionAsync(EventSubRevocationArgs args, CancellationToken ct)
    {
        if (!_moderationSubscriptions.Holds(args.SubscriptionType, args.SubscriptionId))
        {
            return;
        }

        _moderationSubscriptions.Forget(args.SubscriptionType, args.SubscriptionId);
        var generation = _moderationSubscriptions.Generation;
        ChatOrigin? origin;
        lock (_joinLock)
        {
            origin = _origin;
        }

        if (origin is null || eventSubClient.SessionId is not { Length: > 0 } sessionId)
        {
            return;
        }

        var botContextId = channelRegistry?.GetBinding(StreamingPlatform.Twitch)?.BotContextId;
        using var _ = PlatformAuthRequestOptions.UseContext(botContextId);
        var botId = await botUserIdProvider.GetAsync(ct).ConfigureAwait(false);
        if (!origin.IsCurrent || string.IsNullOrWhiteSpace(botId))
        {
            return;
        }

        await SubscribeModerationAsync(generation, args.SubscriptionType, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["broadcaster_user_id"] = origin.Channel.ChannelId,
            ["user_id"] = botId,
        }, sessionId, ct).ConfigureAwait(false);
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

            if (_lastGapStartedAt.HasValue && _lastSubscriptionRestoredAt is null)
            {
                _lastSubscriptionRestoredAt = now;
            }
        }

        return eventBus.PublishAsync(new ChatIngestionStarted(StreamingPlatform.Twitch, now, broadcasterId), CancellationToken.None);
    }

    private Task MarkLeftAsync(out long generation, out IReadOnlyList<string> subscriptionIds, out string? leftChannelId,
        bool trackGap = true)
    {
        var now = timeProvider.GetUtcNow();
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
            if (trackGap && previous != 0)
            {
                _lastGapStartedAt = now;
                _lastSubscriptionRestoredAt = null;
            }
            else if (!trackGap)
            {
                _lastGapStartedAt = null;
                _lastSubscriptionRestoredAt = null;
            }
        }

        _retry.Cancel();

        return previous != 0
            ? eventBus.PublishAsync(new ChatIngestionStopped(StreamingPlatform.Twitch, now, leftChannelId), CancellationToken.None)
            : Task.CompletedTask;
    }
}

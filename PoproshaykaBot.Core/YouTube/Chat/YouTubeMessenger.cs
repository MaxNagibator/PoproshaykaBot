using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Threading.Channels;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeMessenger(
    IYouTubeLiveChatSendClient sendClient,
    IYouTubeActiveBroadcastSource activeBroadcastSource,
    ITargetChannelProvider targetChannelProvider,
    IYouTubeQuotaGovernor quotaGovernor,
    IYouTubeSentMessageTracker sentMessageTracker,
    CommandResponseTracker commandResponseTracker,
    TimeProvider timeProvider,
    ILogger<YouTubeMessenger> logger,
    YouTubeSessionContext? sessionContext = null,
    YouTubeAccountsStore? accountsStore = null,
    ChatDeliveryMetrics? deliveryMetrics = null,
    ChannelCatalogStore? channelCatalog = null)
    : IPlatformMessenger, IChatAccountMessenger, IHostedComponent, IDisposable
{
    public const int QueueCapacity = 256;

    private static readonly TimeSpan SendInterval = TimeSpan.FromMilliseconds(1_000);
    private static readonly TimeSpan MaxDrainTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CommandAndGreetingTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ScheduledBroadcastTtl = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan[] RateLimitDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    ];

    private readonly Lock _sync = new();
    private readonly Dictionary<ReplyKey, DateTimeOffset> _replies = [];
    private readonly HashSet<(DateOnly PacificDate, YouTubeQuotaPriority Priority)> _loggedQuotaSuppressions = [];

    private Channel<YouTubeSendItem> _channel = CreateClosedChannel();
    private CancellationTokenSource? _cts;
    private Task? _backgroundTask;
    private bool _isRunning;
    private bool _disposed;

    private long _sentCount;
    private long _failedCount;
    private long _lastSentAtUtcTicks;

    public string Name => "Отправитель сообщений чата YouTube";

    public int StartOrder => 50;

    public int QueueLength => _channel.Reader.CanCount ? _channel.Reader.Count : 0;

    public long SentCount => Interlocked.Read(ref _sentCount);

    public long FailedCount => Interlocked.Read(ref _failedCount);

    public DateTimeOffset? LastSentAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSentAtUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_disposed || _isRunning)
            {
                return Task.CompletedTask;
            }

            _channel = CreateChannel();
            var cts = new CancellationTokenSource();
            _cts = cts;
            _isRunning = true;
            _backgroundTask = RunAsync(_channel, cts);
        }

        logger.LogInformation("YouTubeMessenger запущен");
        return Task.CompletedTask;
    }

    public async Task StopAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        Channel<YouTubeSendItem> channel;
        CancellationTokenSource? cts;
        Task? backgroundTask;

        lock (_sync)
        {
            if (!_isRunning && _backgroundTask is null)
            {
                return;
            }

            _isRunning = false;
            channel = _channel;
            cts = _cts;
            _cts = null;
            backgroundTask = _backgroundTask;
            _backgroundTask = null;
        }

        logger.LogInformation("YouTubeMessenger: ожидание отправки оставшихся сообщений...");
        channel.Writer.TryComplete();

        if (backgroundTask is null)
        {
            cts?.Dispose();
            return;
        }

        try
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(MaxDrainTimeout);

            await backgroundTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
            logger.LogInformation("YouTubeMessenger: все сообщения отправлены");
        }
        catch (OperationCanceledException timeoutEx)
        {
            var remaining = channel.Reader.CanCount ? channel.Reader.Count : -1;
            logger.LogWarning(
                timeoutEx,
                "YouTubeMessenger: дренаж очереди прерван (в очереди осталось {Remaining}) – принудительная остановка",
                remaining);

            if (cts is not null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await backgroundTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "YouTubeMessenger: фоновая задача завершилась с ошибкой при остановке");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "YouTubeMessenger: фоновая задача завершилась с ошибкой при остановке");
        }
        finally
        {
            cts?.Dispose();
        }
    }

    public ChatEnqueueResult Send(
        string text,
        CommandResponseMark? commandResponse = null,
        ChatSendCategory category = ChatSendCategory.None,
        ChatOrigin? origin = null)
    {
        return Enqueue(text, commandResponse, category, origin, null, null);
    }

    public bool CanSendAs(ChatSenderAccount account)
    {
        return account.Role is PlatformAuthRole.Bot or PlatformAuthRole.Broadcaster
            && accountsStore is not null
            && accountsStore.TryLoadContext(account.Role, account.ContextId, out var settings)
            && settings is not null
            && string.Equals(settings.ChannelId, account.AccountId, StringComparison.Ordinal)
            && YouTubeScopes.IsGranted(settings, YouTubeScopes.ForceSsl)
            && PlatformAuthRoles.HasCredentials(settings.AccessToken, settings.RefreshToken);
    }

    public TrackedChatSend SendTracked(string text, ChatSendCategory category) => SendTracked(text, category, null);

    public TrackedChatSend SendTracked(
        string text,
        ChatSendCategory category,
        CommandResponseMark? commandResponse)
    {
        var completion = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = Enqueue(text, commandResponse, category, null, null, null, completion);
        return new(result, result == ChatEnqueueResult.Queued ? completion.Task : null);
    }

    public TrackedChatSend SendTrackedTo(
        ChatOrigin origin, string text, ChatSendCategory category, CommandResponseMark? commandResponse)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var sender = GetAddressedSender(origin.Channel);
        if (sender is null || !CanSendAs(sender))
        {
            return new(Skip(ChatEnqueueResult.AuthorizationRequired));
        }

        var completion = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = Enqueue(text, commandResponse, category, origin, sender, null, completion, useChannelAddress: true);
        return new(result, result == ChatEnqueueResult.Queued ? completion.Task : null);
    }

    private ChatSenderAccount? GetAddressedSender(ChannelKey key)
    {
        var channel = channelCatalog?.FindEntry(key);
        var assignment = channel?.GetAccountAssignment(PlatformAuthRole.Bot);
        if (channel is not { IsConfigured: true } || assignment is not { IsVerified: true } verified)
        {
            return null;
        }

        return new(verified.Account.AccountId, PlatformAuthRole.Bot, verified.ContextId);
    }

    public async Task<ChatAccountSendResult> SendAsAsync(ChatSenderAccount account, string streamId, string text)
    {
        if (!CanSendAs(account))
        {
            return new(Skip(ChatEnqueueResult.AuthorizationRequired));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        var completion = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = Enqueue(text, null, ChatSendCategory.None, null, account, streamId, completion);
        return result == ChatEnqueueResult.Queued
            ? await completion.Task.ConfigureAwait(false)
            : new(result);
    }

    public async Task<ChatAccountSendResult> SendToAsync(
        ChatSenderAccount account, ChannelKey channel, string? streamId, string text, string? replyToMessageId = null, CommandResponseMark? mark = null)
    {
        var broadcast = activeBroadcastSource.CurrentBroadcast;
        if (replyToMessageId is not null || string.IsNullOrWhiteSpace(streamId)
            || broadcast is null || string.IsNullOrWhiteSpace(broadcast.LiveChatId)
            || channel != ChannelKey.FromId(StreamingPlatform.YouTube, broadcast.ChannelId)
            || !string.Equals(broadcast.VideoId, streamId, StringComparison.Ordinal))
        {
            return new(Skip(ChatEnqueueResult.NotConnected), ChatDeliveryStatus.ChatUnavailable);
        }

        if (!CanSendAs(account))
        {
            return new(Skip(ChatEnqueueResult.AuthorizationRequired), ChatDeliveryStatus.AuthorizationRequired);
        }

        var completion = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var origin = new ChatOrigin(channel, broadcast.LiveChatId);
        var result = Enqueue(text, account.Role == PlatformAuthRole.Bot ? mark : null, ChatSendCategory.Greeting, origin, account, streamId, completion);
        return result == ChatEnqueueResult.Queued
            ? await completion.Task.ConfigureAwait(false)
            : new(result);
    }

    private ChatEnqueueResult Enqueue(
        string text, CommandResponseMark? commandResponse, ChatSendCategory category, ChatOrigin? origin,
        ChatSenderAccount? sender, string? expectedStreamId, TaskCompletionSource<ChatAccountSendResult>? completion = null,
        bool useChannelAddress = false, string? replyId = null)
    {
        var chunks = YouTubeMessageSplitter.Split(text);

        if (chunks.Count == 0)
        {
            return Skip(ChatEnqueueResult.EmptyMessage);
        }

        if (!targetChannelProvider.Current.IsSendingAllowed)
        {
            logger.LogDebug("YouTubeMessenger: отправка пропущена – включён режим наблюдателя");
            return Skip(ChatEnqueueResult.ObserverMode);
        }

        var broadcast = GetBroadcast(useChannelAddress ? origin?.Channel : null);
        var liveChatId = origin?.ChatId ?? broadcast?.LiveChatId;
        var channelKey = origin?.Channel ?? ChannelKey.FromId(StreamingPlatform.YouTube, broadcast?.ChannelId);

        if (string.IsNullOrWhiteSpace(liveChatId) || !IsAddressCurrent(origin, broadcast)
            || (expectedStreamId is not null && !string.Equals(broadcast?.VideoId, expectedStreamId, StringComparison.Ordinal)))
        {
            logger.LogDebug("YouTubeMessenger: отправка пропущена – активный чат эфира отсутствует");
            return Skip(ChatEnqueueResult.NotConnected);
        }

        Channel<YouTubeSendItem> channel;

        lock (_sync)
        {
            if (_disposed || !_isRunning)
            {
                return Skip(ChatEnqueueResult.QueueClosed);
            }

            channel = _channel;
        }

        var priority = ResolvePriority(category, commandResponse);
        var nowUtc = timeProvider.GetUtcNow();
        var pacificDate = PacificQuotaClock.GetWindow(nowUtc).PacificDate;

        if (!quotaGovernor.CanAfford(priority, YouTubeRestLiveChatSendClient.InsertQuotaCost))
        {
            LogQuotaSuppressedOnce(pacificDate, priority, "недостаточно локальной квоты на входе");
            return Skip(ChatEnqueueResult.QuotaBudgetReached);
        }

        var ttl = priority == YouTubeQuotaPriority.ScheduledBroadcast
            ? ScheduledBroadcastTtl
            : CommandAndGreetingTtl;
        ReplyKey? reply = string.IsNullOrWhiteSpace(replyId) ? null : new(liveChatId, replyId, text, category, commandResponse);
        var item = new YouTubeSendItem(chunks, priority, commandResponse, liveChatId, pacificDate, nowUtc + ttl, channelKey,
            origin, sender, completion, useChannelAddress, reply);

        bool accepted;
        lock (_sync)
        {
            if (reply is not null)
            {
                foreach (var (key, expiry) in _replies)
                {
                    if (expiry <= nowUtc)
                    {
                        _replies.Remove(key);
                    }
                }

                if (_replies.ContainsKey(reply))
                {
                    quotaGovernor.RecordDuplicateWrite();
                    return ChatEnqueueResult.Queued;
                }
            }

            accepted = deliveryMetrics?.TryAccept(StreamingPlatform.YouTube, channel.Writer, item)
                ?? channel.Writer.TryWrite(item);
            if (accepted && reply is not null)
            {
                _replies.Add(reply, item.ExpiresAtUtc);
            }
        }
        if (!accepted)
        {
            lock (_sync)
            {
                if (_disposed || !_isRunning || channel.Reader.Completion.IsCompleted)
                {
                    return Skip(ChatEnqueueResult.QueueClosed);
                }
            }

            logger.LogWarning("YouTubeMessenger: очередь переполнена, сообщение отброшено");
            return Skip(ChatEnqueueResult.QueueFull);
        }

        return ChatEnqueueResult.Queued;
    }

    private ChatEnqueueResult Skip(ChatEnqueueResult result) =>
        deliveryMetrics?.RecordSkipped(StreamingPlatform.YouTube, result) ?? result;

    public void Reply(
        string replyToMessageId,
        string callerDisplayName,
        string text,
        CommandResponseMark? commandResponse = null,
        ChatSendCategory category = ChatSendCategory.None,
        ChatOrigin? origin = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Skip(ChatEnqueueResult.EmptyMessage);
            return;
        }

        var outgoingText = ShouldPrependMention(text, callerDisplayName)
            ? CommandResponseRouting.PrependCallerMention(callerDisplayName, text)
            : text;

        var effectiveCategory = category == ChatSendCategory.None && commandResponse is null
            ? ChatSendCategory.Greeting
            : category;

        _ = Enqueue(outgoingText, commandResponse, effectiveCategory, origin, null, null, replyId: replyToMessageId);
    }

    public void Whisper(
        string toUserId,
        string fallbackReplyToMessageId,
        string callerDisplayName,
        string text,
        CommandResponseMark? commandResponse = null,
        ChatSendCategory category = ChatSendCategory.None,
        ChatOrigin? origin = null)
    {
        logger.LogDebug("Личное сообщение на YouTube перенаправлено в публичный чат (площадка не поддерживает личные сообщения)");
        Reply(fallbackReplyToMessageId, callerDisplayName, text, commandResponse, category, origin);
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Channel<YouTubeSendItem> channel;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isRunning = false;
            cts = _cts;
            _cts = null;
            channel = _channel;
        }

        channel.Writer.TryComplete();

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    internal static YouTubeQuotaPriority ResolvePriority(
        ChatSendCategory category,
        CommandResponseMark? commandResponse)
    {
        return category switch
        {
            ChatSendCategory.CommandReply => YouTubeQuotaPriority.CommandReply,
            ChatSendCategory.Greeting => YouTubeQuotaPriority.StandaloneGreeting,
            ChatSendCategory.EventNotification => YouTubeQuotaPriority.StandaloneGreeting,
            ChatSendCategory.ScheduledBroadcast => YouTubeQuotaPriority.ScheduledBroadcast,
            _ => commandResponse is not null
                ? YouTubeQuotaPriority.CommandReply
                : YouTubeQuotaPriority.StandaloneGreeting,
        };
    }

    private static bool ShouldPrependMention(string text, string? callerDisplayName)
    {
        if (string.IsNullOrWhiteSpace(callerDisplayName))
        {
            return false;
        }

        var normalized = callerDisplayName.Trim().TrimStart('@').Trim();

        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        return !ContainsStandaloneMention(text, normalized);
    }

    private static bool ContainsStandaloneMention(string text, string normalizedName)
    {
        var startIndex = 0;

        while (startIndex <= text.Length - normalizedName.Length)
        {
            var matchIndex = text.IndexOf(normalizedName, startIndex, StringComparison.OrdinalIgnoreCase);

            if (matchIndex < 0)
            {
                return false;
            }

            var leftOk = matchIndex == 0 || !IsIdentifierChar(text[matchIndex - 1]);
            var rightIndex = matchIndex + normalizedName.Length;
            var rightOk = rightIndex >= text.Length || !IsIdentifierChar(text[rightIndex]);

            if (leftOk && rightOk)
            {
                return true;
            }

            startIndex = matchIndex + 1;
        }

        return false;
    }

    private static bool IsIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static Channel<YouTubeSendItem> CreateChannel()
    {
        return Channel.CreateBounded<YouTubeSendItem>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    private static Channel<YouTubeSendItem> CreateClosedChannel()
    {
        var channel = CreateChannel();
        channel.Writer.TryComplete();
        return channel;
    }

    private async Task RunAsync(Channel<YouTubeSendItem> channel, CancellationTokenSource runCts)
    {
        var ct = runCts.Token;
        var lastSendStartedAt = DateTimeOffset.MinValue;

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var status = ChatDeliveryStatus.Unconfirmed;
                var sentParts = 0;
                var sendAttempted = false;
                try
                {
                    foreach (var chunk in item.Chunks)
                    {
                        status = CheckSendChunk(item, out var rejectReason);
                        if (status != ChatDeliveryStatus.None)
                        {
                            logger.LogDebug("YouTubeMessenger: сообщение отброшено до отправки ({Reason})", rejectReason);
                            break;
                        }

                        var nowUtc = timeProvider.GetUtcNow();

                        if (lastSendStartedAt != DateTimeOffset.MinValue)
                        {
                            var elapsed = nowUtc - lastSendStartedAt;

                            if (elapsed < SendInterval)
                            {
                                await Task.Delay(SendInterval - elapsed, timeProvider, ct).ConfigureAwait(false);

                                status = CheckSendChunk(item, out var postDelayReason);
                                if (status != ChatDeliveryStatus.None)
                                {
                                    logger.LogDebug("YouTubeMessenger: сообщение отброшено после ожидания интервала ({Reason})", postDelayReason);
                                    break;
                                }
                            }
                        }

                        lastSendStartedAt = timeProvider.GetUtcNow();
                        sendAttempted = true;
                        status = await SendChunkWithRetryAsync(item, chunk, ct).ConfigureAwait(false);

                        if (status != ChatDeliveryStatus.Sent)
                        {
                            break;
                        }

                        sentParts++;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    var cancelStatus = sendAttempted || sentParts > 0
                        ? ChatDeliveryStatus.Unconfirmed
                        : ChatDeliveryStatus.QueueClosed;
                    CompleteDelivery(item, cancelStatus, sentParts);
                    throw;
                }
                catch (Exception ex)
                {
                    status = ChatDeliveryStatus.Unconfirmed;
                    Interlocked.Increment(ref _failedCount);
                    logger.LogWarning(ex, "YouTubeMessenger: неожиданная ошибка при обработке сообщения из очереди");
                }

                CompleteDelivery(item, status, sentParts);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "YouTubeMessenger: фоновая задача очереди остановлена из-за неожиданной ошибки");
        }
        finally
        {
            channel.Writer.TryComplete();
            while (channel.Reader.TryRead(out var pending))
            {
                CompleteDelivery(pending, ChatDeliveryStatus.QueueClosed, 0);
            }

            lock (_sync)
            {
                if (ReferenceEquals(_cts, runCts))
                {
                    _isRunning = false;
                }
            }
        }
    }

    private void CompleteDelivery(YouTubeSendItem item, ChatDeliveryStatus status, int sentParts)
    {
        if (item.Reply is { } reply && sentParts == 0 && status != ChatDeliveryStatus.Unconfirmed)
        {
            lock (_sync)
            {
                if (_replies.GetValueOrDefault(reply) == item.ExpiresAtUtc)
                {
                    _replies.Remove(reply);
                }
            }
        }
        deliveryMetrics?.RecordDelivery(StreamingPlatform.YouTube, status);
        item.Completion?.TrySetResult(new(ChatEnqueueResult.Queued, status, sentParts));
    }

    private async Task<ChatDeliveryStatus> SendChunkWithRetryAsync(YouTubeSendItem item, string chunk, CancellationToken ct)
    {
        var unauthorizedRetries = 0;
        var rateLimitRetries = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var status = CheckSendChunk(item, out var rejectReason);
            if (status != ChatDeliveryStatus.None)
            {
                logger.LogDebug("YouTubeMessenger: повтор отменён ({Reason})", rejectReason);
                return status;
            }

            using var inFlightScope = sentMessageTracker.BeginInFlightSend(
                item.TargetLiveChatId,
                YouTubeChatMessageMapper.NormalizeMessageText(chunk));

            try
            {
                using var _ = PlatformAuthRequestOptions.UseContext(
                    item.Sender?.ContextId ?? sessionContext?.Current?.BotContextId, item.Sender?.AccountId);
                using var pendingMark = commandResponseTracker.BeginSend(item.CommandResponse, StreamingPlatform.YouTube, item.Channel, item.TargetLiveChatId);
                var result = item.Sender?.Role == PlatformAuthRole.Broadcaster
                    ? await sendClient.InsertMessageAsAsync(item.TargetLiveChatId, chunk, item.Priority, PlatformAuthRole.Broadcaster, ct).ConfigureAwait(false)
                    : await sendClient.InsertMessageAsync(item.TargetLiveChatId, chunk, item.Priority, ct).ConfigureAwait(false);

                Interlocked.Increment(ref _sentCount);
                Interlocked.Exchange(ref _lastSentAtUtcTicks, timeProvider.GetUtcNow().UtcTicks);

                pendingMark?.Confirm(result.MessageId);

                inFlightScope.CompleteConfirmed(result.MessageId);

                logger.LogInformation(
                    "YouTubeMessenger: сообщение отправлено в чат {LiveChatId} ({Length} симв.)",
                    item.TargetLiveChatId,
                    chunk.Length);

                return ChatDeliveryStatus.Sent;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                inFlightScope.CompleteUncertain();
                throw;
            }
            catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.Unauthorized)
            {
                inFlightScope.CompleteRejected();

                if (unauthorizedRetries < 1)
                {
                    unauthorizedRetries++;
                    logger.LogDebug("YouTubeMessenger: 401 при отправке, повторная попытка после сброса токена");
                    continue;
                }

                Interlocked.Increment(ref _failedCount);
                logger.LogWarning(ex, "YouTubeMessenger: отправка отклонена из-за ошибки авторизации");
                return ChatDeliveryStatus.AuthorizationRequired;
            }
            catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.RateLimitExceeded)
            {
                inFlightScope.CompleteRejected();

                if (rateLimitRetries < RateLimitDelays.Length)
                {
                    var delay = RateLimitDelays[rateLimitRetries++];
                    logger.LogWarning(
                        "YouTubeMessenger: ограничение частоты 429, повтор через {DelaySeconds} с (попытка {Attempt}/{Max})",
                        (int)delay.TotalSeconds,
                        rateLimitRetries,
                        RateLimitDelays.Length);

                    await Task.Delay(delay, timeProvider, ct).ConfigureAwait(false);
                    continue;
                }

                Interlocked.Increment(ref _failedCount);
                logger.LogWarning(ex, "YouTubeMessenger: исчерпаны повторы 429, сообщение отброшено");
                return ChatDeliveryStatus.Rejected;
            }
            catch (YouTubeApiException ex) when (ex.Kind is YouTubeApiErrorKind.LocalQuotaBudgetReached or YouTubeApiErrorKind.QuotaExceeded)
            {
                inFlightScope.CompleteRejected();

                if (ex.Kind == YouTubeApiErrorKind.QuotaExceeded)
                {
                    quotaGovernor.MarkExhaustedFromServer(PlatformAuthRole.Bot);
                }

                Interlocked.Increment(ref _failedCount);
                var currentPacificDate = PacificQuotaClock.GetWindow(timeProvider.GetUtcNow()).PacificDate;
                LogQuotaSuppressedOnce(currentPacificDate, item.Priority, ex.Message);
                return ChatDeliveryStatus.QuotaExhausted;
            }
            catch (YouTubeApiException ex) when (ex.Kind is YouTubeApiErrorKind.LiveChatEnded
                or YouTubeApiErrorKind.Forbidden
                or YouTubeApiErrorKind.BadRequest
                or YouTubeApiErrorKind.NotFound)
            {
                inFlightScope.CompleteRejected();
                Interlocked.Increment(ref _failedCount);
                logger.LogWarning(ex, "YouTubeMessenger: отправка отклонена YouTube API ({Kind})", ex.Kind);
                return ex.Kind is YouTubeApiErrorKind.LiveChatEnded or YouTubeApiErrorKind.NotFound
                    ? ChatDeliveryStatus.ChatUnavailable
                    : ChatDeliveryStatus.Rejected;
            }
            catch (Exception ex)
            {
                inFlightScope.CompleteUncertain();
                Interlocked.Increment(ref _failedCount);
                logger.LogWarning(ex, "YouTubeMessenger: отправка завершилась с неопределённым исходом – повтор запрещён во избежание дубля");
                return ChatDeliveryStatus.Unconfirmed;
            }
        }
    }

    private ChatDeliveryStatus CheckSendChunk(YouTubeSendItem item, out string reason)
    {
        if (!targetChannelProvider.Current.IsSendingAllowed)
        {
            reason = "режим наблюдателя";
            return ChatDeliveryStatus.ObserverMode;
        }

        if (item.Sender is { } sender && (!CanSendAs(sender)
            || item.UseChannelAddress && item.Channel is { } channel && GetAddressedSender(channel) != sender))
        {
            reason = "выбранная авторизация изменилась";
            return ChatDeliveryStatus.AuthorizationRequired;
        }

        var nowUtc = timeProvider.GetUtcNow();

        if (nowUtc >= item.ExpiresAtUtc)
        {
            reason = "истёк срок ожидания в очереди";
            return ChatDeliveryStatus.Rejected;
        }

        var currentPacificDate = PacificQuotaClock.GetWindow(nowUtc).PacificDate;

        if (currentPacificDate != item.EnqueuedPacificDate)
        {
            reason = "наступили новые тихоокеанские сутки квоты";
            return ChatDeliveryStatus.QuotaExhausted;
        }

        var broadcast = GetBroadcast(item.UseChannelAddress ? item.Channel : null);

        if (!string.Equals(broadcast?.LiveChatId, item.TargetLiveChatId, StringComparison.Ordinal)
            || item.Channel != ChannelKey.FromId(StreamingPlatform.YouTube, broadcast?.ChannelId)
            || item.Origin is { IsCurrent: false })
        {
            reason = "сменился или завершился активный чат";
            return ChatDeliveryStatus.ChatUnavailable;
        }

        reason = string.Empty;
        return ChatDeliveryStatus.None;
    }

    private YouTubeBroadcastSummary? GetBroadcast(ChannelKey? channel) => channel is { } key
        ? activeBroadcastSource.GetActiveBroadcast(key)
        : activeBroadcastSource.CurrentBroadcast;

    private static bool IsAddressCurrent(ChatOrigin? origin, YouTubeBroadcastSummary? broadcast)
    {
        return origin is null || (origin.IsCurrent
            && origin.Channel == ChannelKey.FromId(StreamingPlatform.YouTube, broadcast?.ChannelId)
            && string.Equals(origin.ChatId, broadcast?.LiveChatId, StringComparison.Ordinal));
    }

    private void LogQuotaSuppressedOnce(DateOnly pacificDate, YouTubeQuotaPriority priority, string detail)
    {
        bool firstForDayAndPriority;

        lock (_sync)
        {
            _loggedQuotaSuppressions.RemoveWhere(entry => entry.PacificDate < pacificDate);
            firstForDayAndPriority = _loggedQuotaSuppressions.Add((pacificDate, priority));
        }

        var resetAtUtc = PacificQuotaClock.GetWindow(timeProvider.GetUtcNow()).NextResetAtUtc;

        if (firstForDayAndPriority)
        {
            logger.LogWarning(
                "YouTubeMessenger: отправка приоритета {Priority} приостановлена до сброса квоты {ResetAt:O} ({Detail})",
                priority,
                resetAtUtc,
                detail);
        }
        else
        {
            logger.LogDebug(
                "YouTubeMessenger: отправка приоритета {Priority} пропущена из-за квоты ({Detail})",
                priority,
                detail);
        }
    }

    private sealed record ReplyKey(string ChatId, string MessageId, string Text, ChatSendCategory Category, CommandResponseMark? Mark);

    private sealed record YouTubeSendItem(
        IReadOnlyList<string> Chunks,
        YouTubeQuotaPriority Priority,
        CommandResponseMark? CommandResponse,
        string TargetLiveChatId,
        DateOnly EnqueuedPacificDate,
        DateTimeOffset ExpiresAtUtc,
        ChannelKey? Channel,
        ChatOrigin? Origin,
        ChatSenderAccount? Sender,
        TaskCompletionSource<ChatAccountSendResult>? Completion,
        bool UseChannelAddress,
        ReplyKey? Reply);
}

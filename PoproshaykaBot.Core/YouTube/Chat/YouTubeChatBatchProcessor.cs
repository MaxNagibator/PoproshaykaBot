using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.History;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeChatBatchProcessor : IDisposable
{
    private readonly YouTubeChatMessageMapper _mapper;
    private readonly YouTubeSessionContext _sessionContext;
    private readonly YouTubeAccountsStore _accountsStore;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly YouTubeChatReadSession _readSession;
    private readonly YouTubeChatConnectionStatus _status;
    private readonly YouTubeChatEchoBuffer _echoBuffer;

    internal YouTubeChatBatchProcessor(
        YouTubeChatMessageMapper mapper,
        YouTubeSessionContext sessionContext,
        YouTubeAccountsStore accountsStore,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger logger,
        IYouTubeSentMessageTracker? sentMessageTracker,
        YouTubeChatReadSession readSession,
        Func<bool> isDisposed,
        YouTubeChatConnectionStatus status)
    {
        _mapper = mapper;
        _sessionContext = sessionContext;
        _accountsStore = accountsStore;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _readSession = readSession;
        _status = status;
        _echoBuffer = new(
            sentMessageTracker ?? NullYouTubeSentMessageTracker.Instance,
            timeProvider,
            logger,
            readSession.IsBroadcastCurrent,
            isDisposed,
            (item, liveChatId, channelLabel, botChannelId, broadcasterChannelId, timestamp, origin, ct) =>
                PublishItemAsync(item, liveChatId, channelLabel, botChannelId, broadcasterChannelId, timestamp, origin, ct));
    }

    internal YouTubeChatEchoBuffer.DetachedDrain DetachEchoDrain() => _echoBuffer.Detach();

    public void Dispose() => _echoBuffer.Dispose();

    internal async Task<BatchProcessOutcome> ProcessBatchAsync(
        YouTubeBroadcastSummary broadcast,
        YouTubeChatSessionCursor cursor,
        YouTubeLiveChatBatch batch,
        string channelLabel,
        ChatOrigin origin,
        CancellationToken ct)
    {
        if (!origin.IsCurrent || !_readSession.IsBroadcastCurrent(broadcast))
        {
            return new(SawChatEnded: false, AbortedByBroadcastChange: true);
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var batchResult = cursor.FilterBatch(batch);

        _status.RecordBatch(nowUtc);

        var session = _sessionContext.Current;
        var botChannelId = session?.BotChannelId;
        var broadcasterChannelId = origin.Channel.ChannelId;

        if (string.IsNullOrWhiteSpace(botChannelId))
        {
            botChannelId = _accountsStore.Load(PlatformAuthRole.Bot).ChannelId;
        }

        var sawChatEnded = false;
        var historyScope = ChatHistoryScope.ForYouTube(broadcasterChannelId, cursor.LiveChatId, channelLabel);
        List<(ChatMessage Message, DateTimeOffset Timestamp)> historicalMessages = [];
        List<ChatModerationAction> historicalModerations = [];

        foreach (var item in batchResult.HistoricalItems)
        {
            var itemTimestampUtc = item.PublishedAtUtc ?? cursor.BoundaryUtc;

            if (item.Moderation is { } moderation)
            {
                if (TryMapModeration(moderation, itemTimestampUtc) is { } action)
                {
                    historicalModerations.Add(action);
                }

                if (moderation.ActionKind == YouTubeModerationActionKind.MessageReplaced
                    && moderation.ReplacementItem is { } replacement)
                {
                    var mappedReplacement = _mapper.Map(replacement, channelLabel, botChannelId, broadcasterChannelId, cursor.LiveChatId);
                    if (mappedReplacement.Kind == YouTubeChatMapKind.ChatMessage && mappedReplacement.Message is not null)
                    {
                        historicalMessages.Add((mappedReplacement.Message, replacement.PublishedAtUtc ?? itemTimestampUtc));
                    }
                }

                continue;
            }

            var mapped = _mapper.Map(item, channelLabel, botChannelId, broadcasterChannelId, cursor.LiveChatId);
            if (mapped.Kind == YouTubeChatMapKind.ChatMessage && mapped.Message is not null)
            {
                historicalMessages.Add((mapped.Message, itemTimestampUtc));
            }
        }

        if (origin.IsCurrent && _readSession.IsBroadcastCurrent(broadcast))
        {
            if (historicalMessages.Count > 0)
            {
                await _eventBus.PublishAsync(
                    new RawChatHistoryReceived(historyScope, historicalMessages, historicalModerations),
                    ct).ConfigureAwait(false);
            }
            else
            {
                foreach (var action in historicalModerations)
                {
                    await _eventBus.PublishAsync(new RawChatModerationReceived(historyScope, action), ct).ConfigureAwait(false);
                }
            }

            foreach (var item in batchResult.HistoricalItems)
            {
                cursor.MarkSeen(item);
            }
        }

        foreach (var item in batchResult.LiveItems)
        {
            if (!origin.IsCurrent || !_readSession.IsBroadcastCurrent(broadcast))
            {
                _echoBuffer.DropHeldCandidatesForChat(cursor.LiveChatId);
                return new(sawChatEnded, AbortedByBroadcastChange: true);
            }

            if (item.Kind == YouTubeLiveChatItemKind.ChatEnded)
            {
                sawChatEnded = true;
                continue;
            }

            var messageTimestampUtc = item.PublishedAtUtc ?? nowUtc;

            if (item.Moderation is { } liveModeration)
            {
                if (TryMapModeration(liveModeration, messageTimestampUtc) is { } action)
                {
                    await _eventBus.PublishAsync(new RawChatModerationReceived(historyScope, action), ct).ConfigureAwait(false);
                }

                if (liveModeration.ActionKind == YouTubeModerationActionKind.MessageReplaced
                    && liveModeration.ReplacementItem is { } replacement)
                {
                    await PublishItemAsync(
                        replacement,
                        cursor.LiveChatId,
                        channelLabel,
                        botChannelId,
                        broadcasterChannelId,
                        replacement.PublishedAtUtc ?? messageTimestampUtc,
                        origin,
                        ct,
                        isReplacement: true).ConfigureAwait(false);
                }

                cursor.MarkSeen(item);
                continue;
            }

            if (_echoBuffer.TryHold(
                    cursor.LiveChatId,
                    item,
                    channelLabel,
                    botChannelId,
                    broadcasterChannelId,
                    messageTimestampUtc,
                    nowUtc,
                    origin,
                    ct,
                    out var overflowCandidate))
            {
                if (overflowCandidate is not null && _readSession.IsBroadcastCurrent(overflowCandidate.LiveChatId))
                {
                    await PublishItemAsync(
                        overflowCandidate.Item,
                        overflowCandidate.LiveChatId,
                        overflowCandidate.ChannelLabel,
                        overflowCandidate.BotChannelId,
                        overflowCandidate.BroadcasterChannelId,
                        overflowCandidate.MessageTimestampUtc,
                        overflowCandidate.Origin,
                        ct).ConfigureAwait(false);
                }

                cursor.MarkSeen(item);
                continue;
            }

            await PublishItemAsync(
                item,
                cursor.LiveChatId,
                channelLabel,
                botChannelId,
                broadcasterChannelId,
                messageTimestampUtc,
                origin,
                ct).ConfigureAwait(false);

            cursor.MarkSeen(item);
        }

        if (!_readSession.IsBroadcastCurrent(broadcast))
        {
            return new(sawChatEnded, AbortedByBroadcastChange: true);
        }

        cursor.CompleteBatch(batch, batchResult.LiveItems.Any(static item => item.Kind != YouTubeLiveChatItemKind.ChatEnded));
        return new(sawChatEnded, AbortedByBroadcastChange: false);
    }

    private async Task PublishItemAsync(
        YouTubeLiveChatItem item,
        string? liveChatId,
        string channelLabel,
        string? botChannelId,
        string? broadcasterChannelId,
        DateTimeOffset timestamp,
        ChatOrigin origin,
        CancellationToken ct,
        bool isReplacement = false)
    {
        if (!origin.IsCurrent)
        {
            return;
        }

        var mapped = _mapper.Map(item, channelLabel, botChannelId, broadcasterChannelId, liveChatId);

        if (mapped.Kind == YouTubeChatMapKind.ChatMessage && mapped.Message is not null)
        {
            await _eventBus.PublishAsync(new RawChatMessageReceived(mapped.Message with { Origin = origin }, timestamp, isReplacement), ct).ConfigureAwait(false);

            _status.RecordMessage(timestamp);
        }
    }

    private static ChatModerationAction? TryMapModeration(YouTubeModerationDetails moderation, DateTimeOffset cutoffUtc)
    {
        return moderation.ActionKind switch
        {
            YouTubeModerationActionKind.MessageDeleted => new(
                ChatModerationActionKind.MessageDeleted,
                moderation.TargetMessageId,
                null,
                cutoffUtc),
            YouTubeModerationActionKind.MessageReplaced => new(
                ChatModerationActionKind.MessageReplaced,
                moderation.TargetMessageId,
                null,
                cutoffUtc,
                moderation.ReplacementItem?.Id),
            YouTubeModerationActionKind.AuthorMessagesDeleted
                or YouTubeModerationActionKind.UserBannedTemporary
                or YouTubeModerationActionKind.UserBannedPermanent => new(
                ChatModerationActionKind.AuthorMessagesDeleted,
                null,
                moderation.TargetChannelId,
                cutoffUtc),
            _ => null,
        };
    }

    internal readonly record struct BatchProcessOutcome(bool SawChatEnded, bool AbortedByBroadcastChange);
}

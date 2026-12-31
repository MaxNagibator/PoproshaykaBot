using PoproshaykaBot.Core.YouTube.Chat.Transport;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed record CursorBatchResult(
    IReadOnlyList<YouTubeLiveChatItem> LiveItems,
    IReadOnlyList<YouTubeLiveChatItem> HistoricalItems);

internal sealed class YouTubeChatSessionCursor(
    string liveChatId,
    DateTimeOffset boundaryUtc,
    int seenCapacity = BoundedSeenMessageIdSet.DefaultCapacity)
{
    private readonly BoundedSeenMessageIdSet _seenIds = new(seenCapacity);
    private readonly BoundedSeenMessageIdSet _seenModerationIds = new(seenCapacity);
    private (string Id, YouTubeLiveChatPoll Details)? _lastPoll;

    public string LiveChatId { get; } = liveChatId;

    public DateTimeOffset BoundaryUtc { get; private set; } = boundaryUtc.ToUniversalTime();

    public bool HasTransitionedToLive { get; private set; }

    public string? PageToken { get; private set; }

    public YouTubeChatCursorToken? CursorToken { get; private set; }

    public YouTubeChatTransportKind ActiveTransport { get; private set; }

    public int SeenCount => _seenIds.Count;

    public bool LastBatchWasIdle { get; private set; }

    public int IdleRestPages { get; private set; }

    public int IdleOfficialStreams { get; set; }

    public CursorBatchResult ProcessBatch(YouTubeLiveChatBatch batch)
    {
        var result = FilterBatch(batch);

        foreach (var item in result.HistoricalItems)
        {
            if (item.Kind != YouTubeLiveChatItemKind.ChatEnded)
            {
                MarkSeen(item);
            }
        }

        foreach (var item in result.LiveItems)
        {
            if (item.Kind != YouTubeLiveChatItemKind.ChatEnded)
            {
                MarkSeen(item);
            }
        }

        CompleteBatch(batch, result.LiveItems.Any(static item => item.Kind != YouTubeLiveChatItemKind.ChatEnded));
        return result;
    }

    public CursorBatchResult FilterBatch(YouTubeLiveChatBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var live = new List<YouTubeLiveChatItem>(batch.Items.Count);
        var historical = HasTransitionedToLive ? null : new List<YouTubeLiveChatItem>();
        var batchSeen = new HashSet<(string Id, bool IsModeration)>();

        foreach (var item in batch.Items)
        {
            if (item.Kind == YouTubeLiveChatItemKind.ChatEnded)
            {
                live.Add(item);
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.Id)
                || SeenIdsFor(item).Contains(item.FeedId)
                || !batchSeen.Add((item.FeedId, item.Moderation is not null)))
            {
                continue;
            }

            if (!HasTransitionedToLive)
            {
                if (item.PublishedAtUtc.HasValue && item.PublishedAtUtc.Value.ToUniversalTime() >= BoundaryUtc)
                {
                    live.Add(item);
                }
                else
                {
                    historical!.Add(item);
                }
            }
            else
            {
                live.Add(item);
            }
        }

        return new(live, (IReadOnlyList<YouTubeLiveChatItem>?)historical ?? []);
    }

    public void MarkSeen(YouTubeLiveChatItem item)
    {
        SeenIdsFor(item).TryAdd(item.FeedId);
    }

    private BoundedSeenMessageIdSet SeenIdsFor(YouTubeLiveChatItem item) =>
        item.Moderation is null ? _seenIds : _seenModerationIds;

    public void CompleteBatch(YouTubeLiveChatBatch batch, bool sawLiveItems)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (batch.Transport != YouTubeChatTransportKind.None)
        {
            ActiveTransport = batch.Transport;
        }

        var isEnded = (batch.OfflineAtUtc is not null && !batch.HasContinuation)
            || batch.Items.Any(static item => item.Kind == YouTubeLiveChatItemKind.ChatEnded);

        LastBatchWasIdle = ObserveIdleBatch(batch);
        IdleRestPages = ActiveTransport == YouTubeChatTransportKind.OfficialRest && LastBatchWasIdle
            ? IdleRestPages + 1
            : 0;

        if (isEnded)
        {
            PageToken = null;
            CursorToken = null;
        }
        else if (batch.NextCursor is not null)
        {
            CursorToken = batch.NextCursor;
            PageToken = batch.NextCursor.Value;
        }
        else if (!string.IsNullOrEmpty(batch.NextPageToken))
        {
            PageToken = batch.NextPageToken;
            CursorToken = ActiveTransport != YouTubeChatTransportKind.None
                ? new(ActiveTransport, YouTubeChatMode.LiveChat, batch.NextPageToken)
                : null;
        }

        if (sawLiveItems)
        {
            HasTransitionedToLive = true;
        }
    }

    private bool ObserveIdleBatch(YouTubeLiveChatBatch batch)
    {
        var previous = _lastPoll;
        _lastPoll = null;
        if (!batch.HasContinuation || !ActiveTransport.IsOfficial())
        {
            return false;
        }

        // YouTube прикладывает activePollItem и к страницам без новых сообщений.
        if (batch.Items is not [{ Poll: { IsClosed: false } poll } item])
        {
            return batch.Items.Count == 0;
        }

        _lastPoll = (item.Id, poll);
        return previous is { } last && last.Id == item.Id
            && last.Details.Question == poll.Question && last.Details.Options.SequenceEqual(poll.Options);
    }

    private void ResetIdleState()
    {
        _lastPoll = null;
        LastBatchWasIdle = false;
        IdleRestPages = 0;
        IdleOfficialStreams = 0;
    }

    public YouTubeChatCursorToken? GetCursorTokenFor(YouTubeChatTransportKind nextTransport, YouTubeChatMode nextMode)
    {
        if (CursorToken is null
            || string.IsNullOrWhiteSpace(CursorToken.Value)
            || !IsCompatible(CursorToken.Transport, nextTransport))
        {
            return null;
        }

        if (nextTransport.IsOfficial() || CursorToken.Mode == nextMode)
        {
            return CursorToken;
        }

        return null;
    }

    public void CompleteBatch(string? nextPageToken, bool sawLiveItems)
    {
        if (!string.IsNullOrEmpty(nextPageToken))
        {
            PageToken = nextPageToken;
            if (ActiveTransport != YouTubeChatTransportKind.None)
            {
                CursorToken = new(ActiveTransport, YouTubeChatMode.LiveChat, nextPageToken);
            }
        }

        if (sawLiveItems)
        {
            HasTransitionedToLive = true;
        }
    }

    public void ResetAfterInvalidToken(DateTimeOffset newBoundaryUtc)
    {
        ResetIdleState();
        PageToken = null;
        CursorToken = null;
        HasTransitionedToLive = false;
        BoundaryUtc = newBoundaryUtc.ToUniversalTime();
    }

    public bool PrepareForTransport(
        YouTubeChatTransportKind nextTransport,
        YouTubeChatMode nextMode,
        DateTimeOffset nowUtc)
    {
        if (nextTransport == YouTubeChatTransportKind.None)
        {
            return false;
        }

        if (ActiveTransport == YouTubeChatTransportKind.None)
        {
            ActiveTransport = nextTransport;
            if (CursorToken is not null && !IsCompatible(CursorToken.Transport, nextTransport))
            {
                CursorToken = null;
                PageToken = null;
            }

            return false;
        }

        if (ActiveTransport == nextTransport)
        {
            if (CursorToken is not null && CursorToken.Mode != nextMode)
            {
                CursorToken = null;
                PageToken = null;
            }

            return false;
        }

        ResetIdleState();
        if (IsCompatible(ActiveTransport, nextTransport))
        {
            ActiveTransport = nextTransport;

            if (CursorToken is not null)
            {
                CursorToken = CursorToken with { Transport = nextTransport };
            }

            return false;
        }

        var gapDetected = SeenCount > 0 || HasTransitionedToLive;

        _seenIds.Clear();
        _seenModerationIds.Clear();
        PageToken = null;
        CursorToken = null;
        HasTransitionedToLive = false;
        ActiveTransport = nextTransport;

        if (gapDetected)
        {
            BoundaryUtc = nowUtc.ToUniversalTime();
        }

        return gapDetected;
    }

    private static bool IsCompatible(YouTubeChatTransportKind left, YouTubeChatTransportKind right) =>
        left == right
        || (left.IsOfficial() && right.IsOfficial());
}

using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeChatReadSession(
    Lock sync,
    IYouTubeActiveBroadcastSource streamMonitor,
    IEventBus eventBus,
    TimeProvider timeProvider)
{
    private CancellationTokenSource? _activeStreamCts;
    private TaskCompletionSource? _activeReadTcs;
    private Task? _pendingIngestionStopTask;
    private long _ingestionStopGeneration;
    private string? _ingestionChannelId;
    private YouTubeChatSessionCursor? _cursor;
    private ChatOrigin? _origin;
    private YouTubeBroadcastSummary? _originBroadcast;
    private string? _cursorChannelId;
    private YouTubeBroadcastSummary? _activeStreamBroadcast;

    internal (YouTubeChatSessionCursor Cursor, bool SwitchedChat, bool NewCursor) SelectCursor(string broadcastKey, string broadcasterChannelId)
    {
        lock (sync)
        {
            var switchedChat = _cursor is not null
                && (!string.Equals(_cursor.LiveChatId, broadcastKey, StringComparison.Ordinal)
                    || !string.Equals(_cursorChannelId, broadcasterChannelId, StringComparison.Ordinal));

            var newCursor = _cursor is null || switchedChat;
            if (_cursor is null || switchedChat)
            {
                _cursor = new(broadcastKey, timeProvider.GetUtcNow());
                _cursorChannelId = broadcasterChannelId;
            }

            return (_cursor, switchedChat, newCursor);
        }
    }

    internal bool HasStarted => _ingestionChannelId is not null;

    internal CancellationTokenSource? ActiveReadCancellation => _activeStreamCts;

    internal bool OwnsOrigin(ChatOrigin origin) => ReferenceEquals(_origin, origin);

    internal (CancellationTokenSource? StreamCts, Task? ReadTask, ChatOrigin? ObsoleteOrigin)
        ObserveBroadcastChange(YouTubeBroadcastSummary? activeBroadcast)
    {
        CancellationTokenSource? streamCts = null;
        Task? activeReadTask = null;
        ChatOrigin? obsoleteOrigin = null;

        lock (sync)
        {
            if (!BroadcastMatches(_originBroadcast, activeBroadcast))
            {
                CloseOrigin();
            }

            var activeChanged = !BroadcastMatches(_activeStreamBroadcast, activeBroadcast);

            if (_activeStreamCts is not null && activeChanged)
            {
                streamCts = _activeStreamCts;
            }

            if (activeChanged)
            {
                activeReadTask = _activeReadTcs?.Task;
            }

            var activeKey = GetBroadcastKey(activeBroadcast);
            if (activeKey is null
                || (_cursor is not null
                    && !string.Equals(_cursor.LiveChatId, activeKey, StringComparison.Ordinal)))
            {
                obsoleteOrigin = _origin;
            }

            return (streamCts, activeReadTask, obsoleteOrigin);
        }
    }

    internal static string? GetBroadcastKey(YouTubeBroadcastSummary? broadcast)
    {
        if (broadcast is null || broadcast.IsChatDisabled)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(broadcast.LiveChatId))
        {
            return broadcast.LiveChatId;
        }

        return !string.IsNullOrWhiteSpace(broadcast.VideoId) ? broadcast.VideoId : null;
    }

    internal Task MarkIngestionStartedAsync(ChatOrigin origin, DateTimeOffset at, CancellationToken ct)
    {
        var channelId = origin.Channel.ChannelId;
        lock (sync)
        {
            if (!origin.IsCurrent || _ingestionChannelId is not null)
            {
                return Task.CompletedTask;
            }

            _ingestionChannelId = channelId;
        }

        return eventBus.PublishAsync(new ChatIngestionStarted(StreamingPlatform.YouTube, at, channelId), ct);
    }

    internal Task MarkIngestionStoppedAsync(DateTimeOffset at, CancellationToken ct, ChatOrigin? obsoleteOrigin = null)
    {
        TaskCompletionSource? ownedTcs = null;
        Task? inFlightStop = null;
        long generation = 0;
        string? channelId = null;

        lock (sync)
        {
            if (obsoleteOrigin is not null && !ReferenceEquals(_origin, obsoleteOrigin))
            {
                return Task.CompletedTask;
            }

            channelId = _ingestionChannelId;
            CloseOrigin();
            if (channelId is null)
            {
                inFlightStop = _pendingIngestionStopTask;
            }
            else
            {
                _ingestionChannelId = null;
                generation = ++_ingestionStopGeneration;
                ownedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingIngestionStopTask = ownedTcs.Task;
            }
        }

        if (ownedTcs is not null)
        {
            return PublishIngestionStoppedCoreAsync(at, generation, channelId, ownedTcs);
        }

        return inFlightStop is not null ? inFlightStop.WaitAsync(ct) : Task.CompletedTask;
    }

    private async Task PublishIngestionStoppedCoreAsync(
        DateTimeOffset at,
        long generation,
        string? channelId,
        TaskCompletionSource stopTcs)
    {
        try
        {
            await eventBus.PublishAsync(new ChatIngestionStopped(StreamingPlatform.YouTube, at, channelId), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (sync)
            {
                if (_ingestionStopGeneration == generation)
                {
                    _pendingIngestionStopTask = null;
                }
            }

            stopTcs.TrySetResult();
        }
    }

    internal ActiveStreamScope OpenRead(YouTubeBroadcastSummary broadcast, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var readTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeStreamCts = cts;
        _activeStreamBroadcast = broadcast;
        _activeReadTcs = readTcs;
        return new(cts, readTcs);
    }

    internal void CompleteRead(ActiveStreamScope scope)
    {
        lock (sync)
        {
            if (ReferenceEquals(_activeStreamCts, scope.Cts))
            {
                _activeStreamCts = null;
                _activeStreamBroadcast = null;
            }

            if (ReferenceEquals(_activeReadTcs, scope.ReadTcs))
            {
                _activeReadTcs = null;
            }
        }

        scope.ReadTcs.TrySetResult();
    }

    internal bool IsBroadcastCurrent(YouTubeBroadcastSummary broadcast)
    {
        return BroadcastMatches(streamMonitor.CurrentBroadcast, broadcast);
    }

    internal ChatOrigin GetOrigin(YouTubeBroadcastSummary broadcast, string chatId)
    {
        lock (sync)
        {
            if (_origin is null || !BroadcastMatches(_originBroadcast, broadcast))
            {
                CloseOrigin();
                _origin = new(new(StreamingPlatform.YouTube, broadcast.ChannelId), chatId);
                _originBroadcast = broadcast;
            }

            return _origin;
        }
    }

    internal void CloseOrigin()
    {
        _origin?.Close();
        // A switch can finish after the next origin is created. Keep the closed identity for its cleanup.
        _originBroadcast = null;
    }

    internal bool IsBroadcastCurrent(string liveChatId)
    {
        return string.Equals(GetBroadcastKey(streamMonitor.CurrentBroadcast), liveChatId, StringComparison.Ordinal);
    }

    internal static bool BroadcastMatches(YouTubeBroadcastSummary? current, YouTubeBroadcastSummary? candidate)
    {
        return current is not null
            && candidate is not null
            && current.IsChatDisabled == candidate.IsChatDisabled
            && string.Equals(current.VideoId, candidate.VideoId, StringComparison.Ordinal)
            && string.Equals(current.ChannelId, candidate.ChannelId, StringComparison.Ordinal)
            && string.Equals(current.LiveChatId, candidate.LiveChatId, StringComparison.Ordinal);
    }

    internal readonly record struct ActiveStreamScope(CancellationTokenSource Cts, TaskCompletionSource ReadTcs);
}

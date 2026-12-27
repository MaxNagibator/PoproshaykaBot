using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.YouTube.Chat.Transport;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeChatConnectionStatus(Lock sync, IEventBus eventBus, Func<bool> isDisposed, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<YouTubeChatTransport, TimeSpan> _elapsed = [];
    private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _changedAt;
    private YouTubeChatTransport _lastSelected;

    private void Pause()
    {
        if (_startedAt is { } start)
        {
            var now = _clock.GetUtcNow();
            if (now > start)
            {
                _elapsed[_transport] = _elapsed.GetValueOrDefault(_transport) + (now - start);
            }
            _startedAt = null;
        }
    }

    internal void RecordFallback(string reason)
    {
        lock (sync)
        {
            Pause();
            _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;
        }
    }
    private ConnectionState _state = ConnectionState.Disconnected;
    private ConnectionState _publishedState = ConnectionState.Disconnected;
    private YouTubeChatTransport _transport;
    private ChatReadIssue _issue;
    private ChatReadIssue _publishedIssue;
    private string? _channel;
    private string? _liveChatId;
    private DateTimeOffset? _connectedSince;
    private DateTimeOffset? _lastGapStartedAt;
    private DateTimeOffset? _lastSubscriptionRestoredAt;
    private DateTimeOffset? _lastBatchAt;
    private DateTimeOffset? _lastMessageAt;
    private long _receivedMessages;
    private int _gapCount;
    private int _reconnectAttempt;
    private TimeSpan? _pollingInterval;
    private int _consecutiveRapidCloses;
    private int _idleGrpcDelays;
    private int _idleHttpStreamDelays;
    private int _idleRestDelays;
    private int _endedChatSignals;
    private int _endedChatRefreshes;
    private string? _loggedChatDisabledVideoId;

    internal bool IsConnected => _state == ConnectionState.Connected;

    internal void RecordChatEnd(bool refresh)
    {
        lock (sync)
        {
            _endedChatSignals++;
            if (refresh)
            {
                _endedChatRefreshes++;
            }
        }
    }

    internal void Stopped()
    {
        lock (sync)
        {
            Pause();
            _lastSelected = YouTubeChatTransport.None;
            _state = ConnectionState.Disconnected;
            _transport = YouTubeChatTransport.None;
            _issue = ChatReadIssue.None;
            _connectedSince = null;
            _pollingInterval = null;
            _loggedChatDisabledVideoId = null;
        }
    }

    internal bool WaitForBroadcast(string? channel, string? disabledVideoId, bool chatDisabled)
    {
        lock (sync)
        {
            Pause();
            _lastSelected = YouTubeChatTransport.None;
            _liveChatId = null;
            _connectedSince = null;
            _transport = YouTubeChatTransport.None;
            _state = chatDisabled ? ConnectionState.Disconnected : ConnectionState.Connecting;
            _issue = chatDisabled ? ChatReadIssue.ChatDisabled : ChatReadIssue.WaitingForActiveBroadcast;
            _channel = channel;

            var shouldLog = chatDisabled && !string.Equals(_loggedChatDisabledVideoId, disabledVideoId, StringComparison.Ordinal);
            _loggedChatDisabledVideoId = disabledVideoId;
            return shouldLog;
        }
    }

    internal void ClearDisabledBroadcast()
    {
        lock (sync)
        {
            _loggedChatDisabledVideoId = null;
        }
    }

    internal void SelectChat(string channelLabel, string broadcastKey, bool newCursor)
    {
        lock (sync)
        {
            if (newCursor)
            {
                Pause();
                _lastSelected = YouTubeChatTransport.None;
                _connectedSince = null;
                _lastGapStartedAt = null;
                _lastSubscriptionRestoredAt = null;
                _consecutiveRapidCloses = 0;
            }

            _channel = channelLabel;
            _liveChatId = broadcastKey;
        }
    }

    internal void WaitForTransport(ConnectionState state, ChatReadIssue issue, DateTimeOffset now)
    {
        lock (sync)
        {
            Pause();
            if (issue != ChatReadIssue.WaitingForActiveBroadcast)
            {
                RecordGapStart(now);
            }

            _connectedSince = null;
            _transport = YouTubeChatTransport.None;
            _state = state;
            _issue = issue;
        }
    }

    internal void OpenTransport(YouTubeChatTransportKind transport, bool ingestionStarted, bool sharedAccount = false)
    {
        var mappedTransport = MapTransport(transport);

        lock (sync)
        {
            if (_lastSelected != mappedTransport)
            {
                Pause();
                _consecutiveRapidCloses = 0;
                _changedAt = _clock.GetUtcNow();
                if (_lastSelected != YouTubeChatTransport.None)
                {
                    var transition = $"{_lastSelected} -> {mappedTransport}";
                    _reasons[transition] = _reasons.GetValueOrDefault(transition) + 1;
                }
                if (sharedAccount && _lastSelected == YouTubeChatTransport.None)
                {
                    _reasons["SharedAccount"] = _reasons.GetValueOrDefault("SharedAccount") + 1;
                }
                _lastSelected = mappedTransport;
            }
            var needsConfirmation = !ingestionStarted || _transport != mappedTransport;
            if (_state == ConnectionState.Disconnected || (_state == ConnectionState.Connected && needsConfirmation))
            {
                _state = ConnectionState.Connecting;
                _connectedSince = null;
            }

            _transport = mappedTransport;
            if (_state == ConnectionState.Connecting)
            {
                _issue = ChatReadIssue.None;
            }

            _pollingInterval = null;
        }
    }

    internal void ConfirmTransport(ChatOrigin origin, DateTimeOffset receivedAt)
    {
        lock (sync)
        {
            if (origin.IsCurrent)
            {
                _startedAt ??= receivedAt;
                _state = ConnectionState.Connected;
                _issue = ChatReadIssue.None;
                _connectedSince ??= receivedAt;
                if (_lastGapStartedAt.HasValue)
                {
                    _lastSubscriptionRestoredAt ??= receivedAt;
                }
            }
        }
    }

    internal void RecordTransportBatch(TimeSpan pollingInterval, bool extendedForIdle = false)
    {
        lock (sync)
        {
            _reconnectAttempt = 0;
            _pollingInterval = pollingInterval > TimeSpan.Zero ? pollingInterval : null;
            if (extendedForIdle && _transport == YouTubeChatTransport.GrpcStream)
            {
                _idleGrpcDelays++;
            }
            else if (extendedForIdle && _transport == YouTubeChatTransport.HttpStream)
            {
                _idleHttpStreamDelays++;
            }
            else if (extendedForIdle && _transport == YouTubeChatTransport.RestPolling)
            {
                _idleRestDelays++;
            }
        }
    }

    internal void RecordRetryAfter(YouTubeChatTransportKind transport, TimeSpan delay)
    {
        lock (sync)
        {
            var reason = transport == YouTubeChatTransportKind.OfficialHttpStream ? "HttpStream.RetryAfter" : "REST.RetryAfter";
            _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;
            _pollingInterval = delay;
        }
    }

    internal int RecordStreamClose(bool rapid, DateTimeOffset now)
    {
        lock (sync)
        {
            _reconnectAttempt = 0;
            RecordGapStart(now);
            _consecutiveRapidCloses = rapid ? _consecutiveRapidCloses + 1 : 0;
            return _consecutiveRapidCloses;
        }
    }

    internal void RecordTransportClose()
    {
        lock (sync)
        {
            _reconnectAttempt = 0;
        }
    }

    internal void RecordGap()
    {
        lock (sync)
        {
            _gapCount++;
        }
    }

    internal int Reconnect(ChatReadIssue issue, DateTimeOffset now)
    {
        lock (sync)
        {
            Pause();
            _reconnectAttempt++;
            RecordGapStart(now);
            _state = ConnectionState.Reconnecting;
            _issue = issue;
            return _reconnectAttempt;
        }
    }

    private void RecordGapStart(DateTimeOffset now)
    {
        if (_connectedSince.HasValue && (!_lastGapStartedAt.HasValue || _lastSubscriptionRestoredAt.HasValue))
        {
            _lastGapStartedAt = now;
            _lastSubscriptionRestoredAt = null;
        }
    }

    internal void ResetInactive()
    {
        lock (sync)
        {
            Pause();
            _lastSelected = YouTubeChatTransport.None;
            _state = ConnectionState.Disconnected;
            _transport = YouTubeChatTransport.None;
            _connectedSince = null;
            _pollingInterval = null;
        }
    }

    internal void RecordBatch(DateTimeOffset timestamp)
    {
        lock (sync)
        {
            _lastBatchAt = timestamp;
        }
    }

    internal void RecordMessage(DateTimeOffset timestamp)
    {
        lock (sync)
        {
            _lastMessageAt = timestamp;
            _receivedMessages++;
        }
    }

    internal YouTubeChatStatus CaptureDiagnostics()
    {
        lock (sync)
        {
            var durations = new Dictionary<YouTubeChatTransport, TimeSpan>(_elapsed);
            var now = _clock.GetUtcNow();
            if (_startedAt is { } start && now >= start)
            {
                durations[_transport] = durations.GetValueOrDefault(_transport) + (now - start);
            }

            return new(
                _state,
                _transport,
                _issue,
                _channel,
                _liveChatId,
                _connectedSince,
                _lastBatchAt,
                _lastMessageAt,
                _receivedMessages,
                _gapCount,
                _reconnectAttempt,
                _transport == YouTubeChatTransport.None ? null : _pollingInterval,
                _lastGapStartedAt,
                _lastSubscriptionRestoredAt,
                durations,
                new Dictionary<string, int>(_reasons, StringComparer.Ordinal),
                _changedAt,
                _idleGrpcDelays,
                _idleRestDelays,
                _endedChatSignals,
                _endedChatRefreshes,
                _idleHttpStreamDelays);
        }
    }

    internal async Task PublishIfChangedAsync(CancellationToken ct)
    {
        ConnectionState state;
        ChatReadIssue issue;
        ConnectionState previousPublishedState;
        ChatReadIssue previousPublishedIssue;

        lock (sync)
        {
            if (isDisposed() || (_publishedState == _state && _publishedIssue == _issue))
            {
                return;
            }

            previousPublishedState = _publishedState;
            previousPublishedIssue = _publishedIssue;
            _publishedState = _state;
            _publishedIssue = _issue;
            state = _state;
            issue = _issue;
        }

        try
        {
            await eventBus.PublishAsync(
                new PlatformChatStatusChanged(StreamingPlatform.YouTube, state, issue),
                ct).ConfigureAwait(false);
        }
        catch
        {
            lock (sync)
            {
                if (_publishedState == state && _publishedIssue == issue)
                {
                    _publishedState = previousPublishedState;
                    _publishedIssue = previousPublishedIssue;
                }
            }

            throw;
        }
    }

    private static YouTubeChatTransport MapTransport(YouTubeChatTransportKind transport) =>
        transport switch
        {
            YouTubeChatTransportKind.InnerTube => YouTubeChatTransport.InnerTube,
            YouTubeChatTransportKind.OfficialGrpc => YouTubeChatTransport.GrpcStream,
            YouTubeChatTransportKind.OfficialHttpStream => YouTubeChatTransport.HttpStream,
            YouTubeChatTransportKind.OfficialRest => YouTubeChatTransport.RestPolling,
            _ => YouTubeChatTransport.None,
        };
}

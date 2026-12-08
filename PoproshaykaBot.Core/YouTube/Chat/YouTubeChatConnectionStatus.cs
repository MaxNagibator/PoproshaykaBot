using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.YouTube.Chat.Transport;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeChatConnectionStatus(Lock sync, IEventBus eventBus, Func<bool> isDisposed)
{
    private ConnectionState _state = ConnectionState.Disconnected;
    private ConnectionState _publishedState = ConnectionState.Disconnected;
    private YouTubeChatTransport _transport;
    private ChatReadIssue _issue;
    private ChatReadIssue _publishedIssue;
    private string? _channel;
    private string? _liveChatId;
    private DateTimeOffset? _connectedSince;
    private DateTimeOffset? _lastBatchAt;
    private DateTimeOffset? _lastMessageAt;
    private long _receivedMessages;
    private int _gapCount;
    private int _reconnectAttempt;
    private TimeSpan? _pollingInterval;
    private int _consecutiveRapidCloses;
    private string? _loggedChatDisabledVideoId;

    internal bool IsConnected => _state == ConnectionState.Connected;

    internal void Stopped()
    {
        lock (sync)
        {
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
                _connectedSince = null;
                _consecutiveRapidCloses = 0;
            }

            _channel = channelLabel;
            _liveChatId = broadcastKey;
        }
    }

    internal void WaitForTransport(ConnectionState state, ChatReadIssue issue)
    {
        lock (sync)
        {
            _connectedSince = null;
            _transport = YouTubeChatTransport.None;
            _state = state;
            _issue = issue;
        }
    }

    internal void OpenTransport(YouTubeChatTransportKind transport, bool ingestionStarted)
    {
        var mappedTransport = MapTransport(transport);

        lock (sync)
        {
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
                _state = ConnectionState.Connected;
                _issue = ChatReadIssue.None;
                _connectedSince ??= receivedAt;
            }
        }
    }

    internal void RecordTransportBatch(TimeSpan pollingInterval)
    {
        lock (sync)
        {
            _reconnectAttempt = 0;
            _pollingInterval = pollingInterval > TimeSpan.Zero ? pollingInterval : null;
        }
    }

    internal int RecordGrpcClose(bool rapid)
    {
        lock (sync)
        {
            _reconnectAttempt = 0;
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

    internal int Reconnect(ChatReadIssue issue)
    {
        lock (sync)
        {
            _reconnectAttempt++;
            _state = ConnectionState.Reconnecting;
            _issue = issue;
            return _reconnectAttempt;
        }
    }

    internal void ResetInactive()
    {
        lock (sync)
        {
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
                _transport == YouTubeChatTransport.None ? null : _pollingInterval);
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
            YouTubeChatTransportKind.OfficialRest => YouTubeChatTransport.RestPolling,
            _ => YouTubeChatTransport.None,
        };
}

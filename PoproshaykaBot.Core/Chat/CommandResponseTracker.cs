using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Chat;

public sealed class CommandResponseTracker(TimeProvider timeProvider)
{
    public const int MaxTrackedMessages = 256;

    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly Dictionary<MessageKey, LinkedListNode<Entry>> _byMessageId = [];
    private readonly LinkedList<Entry> _order = new();

    private readonly HashSet<PendingSend> _sending = [];

    internal PendingSend? BeginSend(CommandResponseMark? mark, StreamingPlatform platform, ChannelKey? channel, string? chatId = null)
    {
        if (mark is null) return null;
        var send = new PendingSend(this, platform, channel, chatId, mark);
        lock (_lock) _sending.Add(send);
        return send;
    }

    internal sealed class PendingSend(CommandResponseTracker owner, StreamingPlatform platform, ChannelKey? channel, string? chatId, CommandResponseMark mark) : IDisposable
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Finished => _finished.Task;
        internal StreamingPlatform Platform => platform;
        internal bool Matches(StreamingPlatform p, ChannelKey? ch, string? session) => platform == p && channel == ch && chatId == session;
        internal void Confirm(string? messageId)
        {
            lock (owner._lock)
            {
                if (!owner._sending.Remove(this)) return;
                if (!string.IsNullOrEmpty(messageId)) owner.Expect(platform, messageId, mark, channel, chatId);
                _finished.TrySetResult();
            }
        }
        public void Dispose() => Confirm(null);
    }

    internal async ValueTask<CommandResponseMark?> ConsumeEchoAsync(StreamingPlatform platform, string id, ChannelKey? channel, string? chatId, CancellationToken ct)
    {
        Task[] pending;
        lock (_lock)
        {
            if (TryConsume(platform, id, channel, chatId) is { } mark) return mark;
            if (_sending.Count == 0) return null;
            pending = [.. _sending.Where(s => s.Matches(platform, channel, chatId)).Select(s => s.Finished)];
        }
        if (pending.Length == 0) return null;
        // The echo can precede the REST receipt. Only the exact returned ID can claim an image.
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5), timeProvider, ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* Unconfirmed messages remain ordinary text. */ }
        return TryConsume(platform, id, channel, chatId);
    }

    public int PendingCount
    {
        get
        {
            var now = timeProvider.GetUtcNow();

            lock (_lock)
            {
                DropExpired(now);
                return _byMessageId.Count;
            }
        }
    }

    public void Expect(string messageId, CommandResponseMark mark)
    {
        Expect(StreamingPlatform.Twitch, messageId, mark);
    }

    public void Expect(StreamingPlatform platform, string messageId, CommandResponseMark mark, ChannelKey? channel = null, string? chatId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(mark);

        var key = new MessageKey(platform, channel, chatId, messageId);
        var now = timeProvider.GetUtcNow();

        lock (_lock)
        {
            DropExpired(now);

            if (_byMessageId.TryGetValue(key, out var existing))
            {
                _order.Remove(existing);
                _byMessageId.Remove(key);
            }

            while (_byMessageId.Count >= MaxTrackedMessages && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _byMessageId.Remove(oldest.Value.Key);
            }

            _byMessageId[key] = _order.AddLast(new Entry(key, mark, now + Lifetime));
        }
    }

    public CommandResponseMark? TryConsume(string messageId)
    {
        return TryConsume(StreamingPlatform.Twitch, messageId);
    }

    public CommandResponseMark? TryConsume(StreamingPlatform platform, string messageId, ChannelKey? channel = null, string? chatId = null)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return null;
        }

        var key = new MessageKey(platform, channel, chatId, messageId);
        var now = timeProvider.GetUtcNow();

        lock (_lock)
        {
            DropExpired(now);

            if (!_byMessageId.Remove(key, out var node))
            {
                return null;
            }

            _order.Remove(node);
            return node.Value.Mark;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (var send in _sending.ToArray()) send.Dispose();
            _byMessageId.Clear();
            _order.Clear();
        }
    }

    public void Clear(StreamingPlatform platform)
    {
        lock (_lock)
        {
            foreach (var send in _sending.Where(s => s.Platform == platform).ToArray()) send.Dispose();
            var current = _order.First;

            while (current != null)
            {
                var next = current.Next;

                if (current.Value.Key.Platform == platform)
                {
                    _order.Remove(current);
                    _byMessageId.Remove(current.Value.Key);
                }

                current = next;
            }
        }
    }

    private void DropExpired(DateTimeOffset now)
    {
        while (_order.First is { } oldest && oldest.Value.ExpiresAt <= now)
        {
            _order.RemoveFirst();
            _byMessageId.Remove(oldest.Value.Key);
        }
    }

    private readonly record struct MessageKey(StreamingPlatform Platform, ChannelKey? Channel, string? ChatId, string MessageId);

    private sealed record Entry(MessageKey Key, CommandResponseMark Mark, DateTimeOffset ExpiresAt);
}

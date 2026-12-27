using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed partial class YouTubeMessenger
{
    private readonly record struct Destination(string ChatId, PlatformAuthRole Role, string ContextId, string? AccountId);

    // Один отправитель. Сохраняем порядок в каждом чате, пропуская только адреса с паузой YouTube.
    private sealed class SendQueue(TimeProvider clock, bool closed = false)
    {
        private readonly Lock _sync = new();
        private readonly List<YouTubeSendItem> _items = [];
        private readonly Dictionary<Destination, DateTimeOffset> _retryAt = [];
        private TaskCompletionSource? _changed;
        private bool _inFlight;
        private bool _closed = closed;

        public int Count { get { lock (_sync) { return _items.Count; } } }
        public bool IsClosed { get { lock (_sync) { return _closed; } } }

        public bool TryWrite(YouTubeSendItem item, ChatDeliveryMetrics? metrics)
        {
            lock (_sync)
            {
                // До ответа сервера сохраняем место на случай возврата сообщения в очередь.
                if (_closed || _items.Count + (_inFlight ? 1 : 0) >= QueueCapacity)
                {
                    return false;
                }

                metrics?.RecordAccepted(StreamingPlatform.YouTube);
                _items.Add(item);
                _changed?.TrySetResult();
                return true;
            }
        }

        public void Complete()
        {
            lock (_sync)
            {
                _closed = true;
                _changed?.TrySetResult();
            }
        }

        public YouTubeSendItem[] Drain()
        {
            lock (_sync)
            {
                var pending = _items.ToArray();
                _items.Clear();
                return pending;
            }
        }

        public void Pause(Destination target, DateTimeOffset until)
        {
            lock (_sync)
            {
                _retryAt[target] = until;
            }
        }

        public void Finish(YouTubeSendItem? retry = null)
        {
            lock (_sync)
            {
                _inFlight = false;
                if (retry is not null)
                {
                    // Сначала повтор, затем более поздние ответы тому же чату.
                    _items.Insert(0, retry);
                }
            }
        }

        public async ValueTask<YouTubeSendItem?> TakeAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Task changed;
                TimeSpan wait = Timeout.InfiniteTimeSpan;
                lock (_sync)
                {
                    if (_closed && _items.Count == 0)
                    {
                        return null;
                    }

                    var now = clock.GetUtcNow();
                    foreach (var (target, until) in _retryAt)
                    {
                        if (until <= now)
                        {
                            _retryAt.Remove(target);
                        }
                    }

                    for (var i = 0; i < _items.Count; i++)
                    {
                        var item = _items[i];
                        if (_retryAt.TryGetValue(item.Target, out var retryAt))
                        {
                            if (retryAt < item.ExpiresAtUtc)
                            {
                                var remaining = retryAt - now;
                                if (wait == Timeout.InfiniteTimeSpan || remaining < wait)
                                {
                                    wait = remaining;
                                }
                                continue;
                            }
                            item.ExpiresBeforeRetry = true;
                        }

                        _items.RemoveAt(i);
                        _inFlight = true;
                        return item;
                    }

                    _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    changed = _changed.Task;
                }

                try
                {
                    await changed.WaitAsync(wait, clock, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Срок ожидания одного из чатов истёк.
                }
            }
        }
    }

    private Destination GetDestination(string chatId, ChatSenderAccount? sender)
    {
        var session = sessionContext?.Current;
        return new(chatId, sender?.Role ?? PlatformAuthRole.Bot,
            AuthContextIds.Normalize(sender?.ContextId ?? session?.BotContextId), sender?.AccountId ?? session?.BotChannelId);
    }
}

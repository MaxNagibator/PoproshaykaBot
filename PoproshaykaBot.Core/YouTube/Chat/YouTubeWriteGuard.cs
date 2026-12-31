using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.YouTube.Quota;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeWriteGuard(IYouTubeQuotaGovernor quota)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<Key, TaskCompletionSource<ChatModerationOutcome>> _pending = [];
    private readonly HashSet<Key> _confirmed = [];
    private readonly Queue<Key> _order = [];

    internal readonly record struct Key(ChatSenderAccount Actor, string ChatId, string Action, string Target);

    internal async Task<ChatModerationOutcome> RunAsync(Key key, bool terminal,
        Func<Task<ChatModerationOutcome>> send, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<ChatModerationOutcome> completion;
        bool joined;
        lock (_sync)
        {
            if (terminal && _confirmed.Contains(key))
            {
                quota.RecordDuplicateWrite();
                return ChatModerationOutcome.Confirmed;
            }

            joined = _pending.TryGetValue(key, out var existing);
            completion = existing ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!joined)
            {
                _pending.Add(key, completion);
            }
        }

        if (joined)
        {
            quota.RecordDuplicateWrite();
            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            var result = await send().ConfigureAwait(false);
            if (terminal && result == ChatModerationOutcome.Confirmed)
            {
                lock (_sync)
                {
                    if (_order.Count >= BoundedSeenMessageIdSet.DefaultCapacity)
                    {
                        _confirmed.Remove(_order.Dequeue());
                    }
                    _confirmed.Add(key);
                    _order.Enqueue(key);
                }
            }
            completion.SetResult(result);
        }
        catch (OperationCanceledException ex)
        {
            completion.SetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.SetException(ex);
        }
        finally
        {
            lock (_sync)
            {
                _pending.Remove(key);
            }
        }

        return await completion.Task.ConfigureAwait(false);
    }
}

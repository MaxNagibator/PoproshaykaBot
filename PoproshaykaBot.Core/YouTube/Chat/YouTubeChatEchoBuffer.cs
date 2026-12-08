using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal sealed class YouTubeChatEchoBuffer(
    IYouTubeSentMessageTracker sentMessageTracker,
    TimeProvider timeProvider,
    ILogger logger,
    Func<string, bool> isBroadcastCurrent,
    Func<bool> isDisposed,
    Func<YouTubeLiveChatItem, string, string, string?, string?, DateTimeOffset, ChatOrigin, CancellationToken, Task> publishItem)
    : IDisposable
{
    private const int MaxHeldEchoCandidates = 32;
    private static readonly TimeSpan MaxEchoHoldDuration = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxMatchingTextEchoHoldDuration = TimeSpan.FromSeconds(35);

    private readonly Lock _holdSync = new();
    private readonly Queue<HeldEchoCandidate> _heldCandidates = new();

    private CancellationTokenSource? _holdDrainCts;
    private CancellationToken _holdParentCt;
    private Task? _holdDrainTask;

    internal bool TryHold(
        string liveChatId,
        YouTubeLiveChatItem item,
        string channelLabel,
        string? botChannelId,
        string? broadcasterChannelId,
        DateTimeOffset messageTimestampUtc,
        DateTimeOffset nowUtc,
        ChatOrigin origin,
        CancellationToken ct,
        out HeldEchoCandidate? overflowCandidate)
    {
        overflowCandidate = null;

        if (item.Kind != YouTubeLiveChatItemKind.TextMessage
            || string.IsNullOrWhiteSpace(botChannelId)
            || !string.Equals(item.Author.ChannelId, botChannelId, StringComparison.Ordinal))
        {
            return false;
        }

        var isSharedAccount = string.Equals(botChannelId, broadcasterChannelId, StringComparison.Ordinal)
            || item.Author.IsChatOwner;

        if (!isSharedAccount || sentMessageTracker.Contains(item.Id, liveChatId))
        {
            return false;
        }

        var watermarkSeq = sentMessageTracker.CaptureInFlightWatermark(liveChatId);

        lock (_holdSync)
        {
            var hasPendingForChat = HasHeldCandidatesForChatLocked(liveChatId);

            if (watermarkSeq == 0 && !hasPendingForChat)
            {
                return false;
            }

            if (_heldCandidates.Count >= MaxHeldEchoCandidates)
            {
                overflowCandidate = _heldCandidates.Dequeue();
            }

            var incomingText = YouTubeChatMessageMapper.NormalizeMessageText(
                string.IsNullOrWhiteSpace(item.MessageText) ? item.DisplayMessage : item.MessageText);
            var holdDuration = watermarkSeq > 0
                && sentMessageTracker.HasInFlightMatchingText(liveChatId, watermarkSeq, incomingText)
                ? MaxMatchingTextEchoHoldDuration
                : MaxEchoHoldDuration;

            _heldCandidates.Enqueue(new(
                liveChatId,
                item,
                channelLabel,
                botChannelId,
                broadcasterChannelId,
                watermarkSeq,
                messageTimestampUtc,
                nowUtc + holdDuration,
                origin));

            EnsureHoldDrainRunningLocked(ct);
            return true;
        }
    }

    private bool HasHeldCandidatesForChatLocked(string liveChatId)
    {
        foreach (var candidate in _heldCandidates)
        {
            if (string.Equals(candidate.LiveChatId, liveChatId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void EnsureHoldDrainRunningLocked(CancellationToken parentCt)
    {
        if (_holdDrainTask is not null && !_holdDrainTask.IsCompleted)
        {
            return;
        }

        _holdParentCt = parentCt;
        _holdDrainCts?.Dispose();
        var drainCts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        _holdDrainCts = drainCts;
        _holdDrainTask = Task.Run(() => DrainHeldCandidatesAsync(drainCts), CancellationToken.None);
    }

    private async Task DrainHeldCandidatesAsync(CancellationTokenSource drainCts)
    {
        var holdCt = drainCts.Token;

        try
        {
            while (!holdCt.IsCancellationRequested)
            {
                HeldEchoCandidate? head;

                lock (_holdSync)
                {
                    if (!_heldCandidates.TryPeek(out head))
                    {
                        return;
                    }
                }

                if (!isBroadcastCurrent(head.LiveChatId))
                {
                    DropHeldCandidatesForChat(head.LiveChatId);
                    continue;
                }

                if (head.WatermarkSeq > 0 && !sentMessageTracker.Contains(head.Item.Id, head.LiveChatId))
                {
                    var remaining = head.ExpiresAtUtc - timeProvider.GetUtcNow();

                    if (remaining > TimeSpan.Zero)
                    {
                        await sentMessageTracker.WaitUntilCompletedOrMatchedAsync(
                            head.LiveChatId,
                            head.WatermarkSeq,
                            head.Item.Id,
                            remaining,
                            timeProvider,
                            holdCt).ConfigureAwait(false);
                    }
                }

                HeldEchoCandidate? released = null;

                lock (_holdSync)
                {
                    if (_heldCandidates.TryPeek(out var currentHead) && ReferenceEquals(currentHead, head))
                    {
                        released = _heldCandidates.Dequeue();
                    }
                }

                if (released is not null && !holdCt.IsCancellationRequested && isBroadcastCurrent(released.LiveChatId))
                {
                    await publishItem(
                        released.Item,
                        released.LiveChatId,
                        released.ChannelLabel,
                        released.BotChannelId,
                        released.BroadcasterChannelId,
                        released.MessageTimestampUtc,
                        released.Origin,
                        holdCt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (holdCt.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "YouTubeChatIngestionService: ошибка в буфере согласования эха");
        }
        finally
        {
            lock (_holdSync)
            {
                if (ReferenceEquals(_holdDrainCts, drainCts))
                {
                    _holdDrainTask = null;

                    if (_heldCandidates.Count > 0 && !_holdParentCt.IsCancellationRequested && !isDisposed())
                    {
                        EnsureHoldDrainRunningLocked(_holdParentCt);
                    }
                }
            }
        }
    }

    internal DetachedDrain Detach()
    {
        lock (_holdSync)
        {
            _heldCandidates.Clear();
            var drain = new DetachedDrain(_holdDrainCts, _holdDrainTask);
            _holdDrainCts = null;
            _holdDrainTask = null;
            return drain;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? holdDrainCts;

        lock (_holdSync)
        {
            _heldCandidates.Clear();
            holdDrainCts = _holdDrainCts;
            _holdDrainCts = null;
        }

        if (holdDrainCts is not null)
        {
            try
            {
                holdDrainCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            holdDrainCts.Dispose();
        }
    }

    internal void DropHeldCandidatesForChat(string liveChatId)
    {
        lock (_holdSync)
        {
            if (_heldCandidates.Count == 0)
            {
                return;
            }

            var retained = _heldCandidates.Count;

            for (var i = 0; i < retained; i++)
            {
                var candidate = _heldCandidates.Dequeue();

                if (!string.Equals(candidate.LiveChatId, liveChatId, StringComparison.Ordinal))
                {
                    _heldCandidates.Enqueue(candidate);
                }
            }
        }
    }

    internal sealed record HeldEchoCandidate(
        string LiveChatId,
        YouTubeLiveChatItem Item,
        string ChannelLabel,
        string? BotChannelId,
        string? BroadcasterChannelId,
        long WatermarkSeq,
        DateTimeOffset MessageTimestampUtc,
        DateTimeOffset ExpiresAtUtc,
        ChatOrigin Origin);

    internal readonly record struct DetachedDrain(CancellationTokenSource? Cts, Task? DrainTask)
    {
        internal async Task CancelAndWaitAsync()
        {
            if (Cts is not null)
            {
                await Cts.CancelAsync().ConfigureAwait(false);
            }

            if (DrainTask is not null)
            {
                try
                {
                    await DrainTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            Cts?.Dispose();
        }
    }
}

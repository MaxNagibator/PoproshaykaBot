using PoproshaykaBot.Core.Diagnostics;
using System.Collections.Concurrent;

namespace PoproshaykaBot.Core.Infrastructure.Events;

public sealed class EventBusMetrics
{
    private const int RetainedPublications = 10;

    private readonly ConcurrentDictionary<string, TypeCounters> _byType = new(StringComparer.Ordinal);
    private readonly Lock _historyLock = new();
    private readonly Lock _subscriptionLock = new();
    private readonly PriorityQueue<EventPublicationTiming, TimeSpan> _longest = new();

    private long _publishedTotal;
    private long _handlerFailures;
    private long _continuationsStarted;
    private long _continuationFailures;
    private long _subscriptionsAdded;
    private long _subscriptionsRemoved;

    internal void RecordSubscriptionAdded()
    {
        lock (_subscriptionLock)
        {
            _subscriptionsAdded++;
        }
    }

    internal void RecordSubscriptionRemoved()
    {
        lock (_subscriptionLock)
        {
            _subscriptionsRemoved++;
        }
    }

    internal (long Added, long Removed, long Remaining) CaptureSubscriptions()
    {
        lock (_subscriptionLock)
        {
            return (_subscriptionsAdded, _subscriptionsRemoved, _subscriptionsAdded - _subscriptionsRemoved);
        }
    }

    public void RecordPublish(string eventType, TimeSpan duration, DateTimeOffset publishedAt)
    {
        Interlocked.Increment(ref _publishedTotal);
        _byType.GetOrAdd(eventType, static _ => new()).AddPublish(duration, publishedAt);
    }

    public void RecordHandlerFailure(string eventType)
    {
        Interlocked.Increment(ref _handlerFailures);
        _byType.GetOrAdd(eventType, static _ => new()).AddHandlerFailure();
    }

    internal void RecordPublish(string eventType, TimeSpan duration, DateTimeOffset publishedAt,
        DateTimeOffset startedAt, EventHandlerTiming[] handlers, int handlerCount)
    {
        RecordPublish(eventType, duration, publishedAt);
        lock (_historyLock)
        {
            if (_longest.Count == RetainedPublications)
            {
                _longest.TryPeek(out _, out var shortest);
                if (duration <= shortest)
                {
                    return;
                }

                _longest.Dequeue();
            }

            var timings = handlerCount == handlers.Length ? handlers : handlers[..handlerCount];
            _longest.Enqueue(new(eventType, startedAt, duration, timings), duration);
        }
    }

    public void RecordContinuationStarted()
    {
        Interlocked.Increment(ref _continuationsStarted);
    }

    public void RecordContinuationFailure()
    {
        Interlocked.Increment(ref _continuationFailures);
    }

    public EventBusStatistics Snapshot() => Snapshot(includeHistory: true);

    internal EventBusStatistics Snapshot(bool includeHistory)
    {
        var byType = _byType
            .Select(pair => pair.Value.ToStatistics(pair.Key))
            .OrderByDescending(item => item.PublishCount)
            .ThenBy(item => item.EventType, StringComparer.Ordinal)
            .ToArray();

        return new(Interlocked.Read(ref _publishedTotal),
            Interlocked.Read(ref _handlerFailures),
            Interlocked.Read(ref _continuationsStarted),
            Interlocked.Read(ref _continuationFailures),
            byType,
            includeHistory ? CaptureLongestPublications() : null);
    }

    private EventPublicationTiming[] CaptureLongestPublications()
    {
        lock (_historyLock)
        {
            return _longest.UnorderedItems
                .Select(item => item.Element)
                .OrderByDescending(item => item.Duration)
                .ThenBy(item => item.StartedAt)
                .ToArray();
        }
    }

    private sealed class TypeCounters
    {
        private long _publishCount;
        private long _handlerFailureCount;
        private long _totalDurationTicks;
        private long _maxDurationTicks;
        private long _lastPublishedAtUtcTicks;

        private static void RaiseTo(ref long target, long value)
        {
            var observed = Interlocked.Read(ref target);

            while (value > observed)
            {
                var previous = Interlocked.CompareExchange(ref target, value, observed);

                if (previous == observed)
                {
                    break;
                }

                observed = previous;
            }
        }

        public void AddPublish(TimeSpan duration, DateTimeOffset publishedAt)
        {
            Interlocked.Increment(ref _publishCount);
            Interlocked.Add(ref _totalDurationTicks, duration.Ticks);

            RaiseTo(ref _maxDurationTicks, duration.Ticks);
            RaiseTo(ref _lastPublishedAtUtcTicks, publishedAt.UtcTicks);
        }

        public void AddHandlerFailure()
        {
            Interlocked.Increment(ref _handlerFailureCount);
        }

        public EventTypeStatistics ToStatistics(string eventType)
        {
            var lastPublishedAt = new DateTimeOffset(Interlocked.Read(ref _lastPublishedAtUtcTicks), TimeSpan.Zero);

            return new(eventType,
                Interlocked.Read(ref _publishCount),
                Interlocked.Read(ref _handlerFailureCount),
                TimeSpan.FromTicks(Interlocked.Read(ref _totalDurationTicks)),
                TimeSpan.FromTicks(Interlocked.Read(ref _maxDurationTicks)),
                lastPublishedAt);
        }
    }
}

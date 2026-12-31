namespace PoproshaykaBot.Core.Diagnostics;

public readonly record struct EventHandlerTiming(string Handler, DateTimeOffset StartedAt, TimeSpan Duration);

public sealed record EventPublicationTiming(
    string EventType,
    DateTimeOffset StartedAt,
    TimeSpan Duration,
    IReadOnlyList<EventHandlerTiming> Handlers);

public sealed record EventBusStatistics(
    long PublishedTotal,
    long HandlerFailures,
    long ContinuationsStarted,
    long ContinuationFailures,
    IReadOnlyList<EventTypeStatistics> ByType,
    IReadOnlyList<EventPublicationTiming>? LongestPublications = null);

namespace PoproshaykaBot.Core.Diagnostics;

public sealed record ScheduledJobStatus(
    ScheduledJob Job,
    TimeSpan? Interval,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt,
    string? LastError,
    bool? IsActive = null,
    int? SentCount = null,
    Guid? RuleId = null,
    string? Title = null,
    string? Delivery = null);

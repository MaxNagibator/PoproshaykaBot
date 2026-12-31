using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Statistics;

public sealed class StreamSessionInterval
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ObservationBoundary OpenReason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ObservationBoundary CloseReason { get; set; }

    internal StreamSessionInterval Clone() => (StreamSessionInterval)MemberwiseClone();

    [JsonIgnore]
    public TimeSpan Duration => EndedAt > StartedAt ? EndedAt - StartedAt : TimeSpan.Zero;

    public static List<StreamSessionInterval> Normalize(
        IEnumerable<StreamSessionInterval> intervals,
        DateTimeOffset from,
        DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(intervals);

        var merged = new List<StreamSessionInterval>();

        var clipped = intervals
            .OfType<StreamSessionInterval>()
            .Select(interval => new StreamSessionInterval
            {
                StartedAt = Max(interval.StartedAt, from),
                EndedAt = Min(interval.EndedAt, to),
                OpenReason = interval.StartedAt < from ? ObservationBoundary.SessionBoundary : interval.OpenReason,
                CloseReason = interval.EndedAt > to ? ObservationBoundary.SessionBoundary : interval.CloseReason,
            })
            .Where(interval => interval.EndedAt > interval.StartedAt)
            .OrderBy(interval => interval.StartedAt);

        foreach (var interval in clipped)
        {
            if (merged.Count > 0 && interval.StartedAt <= merged[^1].EndedAt)
            {
                var previous = merged[^1];
                if (previous.StartedAt == interval.StartedAt && previous.OpenReason == ObservationBoundary.None)
                {
                    previous.OpenReason = interval.OpenReason;
                }

                if (interval.EndedAt > previous.EndedAt ||
                    (interval.EndedAt == previous.EndedAt && previous.CloseReason == ObservationBoundary.None))
                {
                    previous.EndedAt = interval.EndedAt;
                    previous.CloseReason = interval.CloseReason;
                }

                continue;
            }

            merged.Add(interval);
        }

        return merged;
    }

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
}

using PoproshaykaBot.Core.Platforms;
using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Statistics;

public sealed class BroadcastPlatformRecord
{
    public StreamingPlatform Platform { get; set; }

    public string Channel { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChannelId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ProjectionSessionId { get; set; }

    public string? StreamId { get; set; }

    [JsonIgnore]
    public ChannelKey? ChannelKey => Platforms.ChannelKey.FromId(Platform, ChannelId);

    public DateTimeOffset StartedAt { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DateTimeOffset>? MergedStartedAts { get; set; }

    public DateTimeOffset EndedAt { get; set; }

    public string? Title { get; set; }

    public string? Game { get; set; }

    public long MessageCount { get; set; }

    public int ChatterCount { get; set; }

    public int PeakViewers { get; set; }

    public int AverageViewers { get; set; }

    public List<StreamSessionChatter> Chatters { get; set; } = [];

    public List<StreamSessionSegment> Segments { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StreamSessionInterval>? TrackedIntervals { get; set; }

    [JsonIgnore]
    public TimeSpan Duration => EndedAt > StartedAt ? EndedAt - StartedAt : TimeSpan.Zero;

    [JsonIgnore]
    public TimeSpan? TrackedDuration => TrackedIntervals == null
        ? null
        : StreamSessionInterval.Normalize(TrackedIntervals, StartedAt, EndedAt)
            .Aggregate(TimeSpan.Zero, (sum, interval) => sum + interval.Duration);

    internal BroadcastPlatformRecord Clone()
    {
        var copy = (BroadcastPlatformRecord)MemberwiseClone();
        copy.MergedStartedAts = MergedStartedAts is null ? null : [.. MergedStartedAts];
        // Снимок сохраняет пропуски старых JSON-файлов. Интервалы отфильтрует Normalize.
        copy.Chatters = Chatters?.ConvertAll(static item => item?.Clone()!)!;
        copy.Segments = Segments.ConvertAll(static item => item?.Clone()!);
        copy.TrackedIntervals = TrackedIntervals?.ConvertAll(static item => item?.Clone()!);
        return copy;
    }

    public void EnsureSegments()
    {
        if (Segments.Count > 0)
        {
            return;
        }

        Segments.Add(new()
        {
            StartedAt = StartedAt,
            EndedAt = EndedAt > StartedAt ? EndedAt : StartedAt,
            Title = Title,
            Game = Game,
            MessageCount = MessageCount,
            PeakViewers = PeakViewers,
            AverageViewers = AverageViewers,
        });
    }

    public StreamSessionRecord ToTwitchSessionRecord(Guid broadcastId, bool isHidden)
    {
        var session = new StreamSessionRecord
        {
            Id = broadcastId,
            Channel = Channel,
            StartedAt = StartedAt,
            EndedAt = EndedAt,
            Title = Title,
            Game = Game,
            MessageCount = MessageCount,
            ChatterCount = Chatters.Count > 0 ? Chatters.Count : ChatterCount,
            PeakViewers = PeakViewers,
            AverageViewers = AverageViewers,
            IsHidden = isHidden,
            Chatters = Chatters.ConvertAll(static item => item.Clone()),
            Segments = Segments.ConvertAll(static item => item.Clone()),
            TrackedIntervals = TrackedIntervals?.ConvertAll(static item => item.Clone()),
        };

        session.EnsureSegments();
        return session;
    }

    public static BroadcastPlatformRecord FromTwitchSession(StreamSessionRecord session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var platform = new BroadcastPlatformRecord
        {
            Platform = StreamingPlatform.Twitch,
            Channel = session.Channel,
            StartedAt = session.StartedAt,
            EndedAt = session.EndedAt,
            Title = session.Title,
            Game = session.Game,
            MessageCount = session.MessageCount,
            ChatterCount = session.Chatters.Count > 0 ? session.Chatters.Count : session.ChatterCount,
            PeakViewers = session.PeakViewers,
            AverageViewers = session.AverageViewers,
            Chatters = session.Chatters.ConvertAll(static item => item.Clone()),
            Segments = session.Segments.ConvertAll(static item => item.Clone()),
            TrackedIntervals = session.TrackedIntervals?.ConvertAll(static item => item.Clone()),
        };

        platform.EnsureSegments();
        return platform;
    }
}

using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Statistics;

public sealed record BroadcastTimelineEntry(
    Guid BroadcastId,
    StreamingPlatform Platform,
    string Channel,
    string? ChannelId,
    string? StreamId,
    string? Title,
    DateTimeOffset BroadcastStartedAt,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt)
{
    public DateTimeOffset EffectiveStart => StartedAt == default ? BroadcastStartedAt : StartedAt;
}

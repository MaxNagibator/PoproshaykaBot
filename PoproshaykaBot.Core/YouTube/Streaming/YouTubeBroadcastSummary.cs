namespace PoproshaykaBot.Core.YouTube.Streaming;

public sealed record YouTubeBroadcastSummary(
    string VideoId,
    string ChannelId,
    string ChannelTitle,
    string LiveChatId,
    string Title,
    DateTimeOffset StartedAtUtc,
    string? Description = null,
    string? PrivacyStatus = null,
    DateTimeOffset? ScheduledStartTimeUtc = null)
{
    internal bool IsChatDisabled { get; init; }

    internal int? DiscoveredViewers { get; init; }
}

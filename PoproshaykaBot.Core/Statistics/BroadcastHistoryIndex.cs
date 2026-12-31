using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Statistics;

// Настройки и чат читают последний целый снимок без ожидания записи файлов.
// Модели эфиров и их изменяемые коллекции в снимок не попадают.
internal sealed record BroadcastHistoryIndex(
    long Version,
    IReadOnlyDictionary<ChannelKey, string> ChannelNames,
    IReadOnlyList<BroadcastTimelineEntry> VisibleTimeline)
{
    public static BroadcastHistoryIndex Build(IReadOnlyList<BroadcastRecord> broadcasts, long version)
    {
        return new(version, BuildNames(broadcasts), BuildTimeline(broadcasts));
    }

    public BroadcastHistoryIndex WithUpdatedVisibility(IReadOnlyList<BroadcastRecord> broadcasts)
    {
        return new(Version + 1, ChannelNames, BuildTimeline(broadcasts));
    }

    private static IReadOnlyDictionary<ChannelKey, string> BuildNames(IReadOnlyList<BroadcastRecord> broadcasts)
    {
        var names = new Dictionary<ChannelKey, string>();
        foreach (var broadcast in broadcasts)
        {
            foreach (var platform in broadcast.Platforms)
            {
                if (!Enum.IsDefined(platform.Platform) || string.IsNullOrWhiteSpace(platform.ChannelId))
                {
                    continue;
                }

                var key = new ChannelKey(platform.Platform, platform.ChannelId.Trim());
                names.TryAdd(key, string.IsNullOrWhiteSpace(platform.Channel) ? key.ChannelId : platform.Channel.Trim());
            }
        }

        return names.AsReadOnly();
    }

    private static IReadOnlyList<BroadcastTimelineEntry> BuildTimeline(IReadOnlyList<BroadcastRecord> broadcasts)
    {
        var timeline = new List<BroadcastTimelineEntry>();
        foreach (var broadcast in broadcasts.Where(static b => !b.IsHidden).OrderBy(static b => b.StartedAt))
        {
            foreach (var platform in broadcast.Platforms)
            {
                var end = platform.EndedAt > platform.StartedAt
                    ? platform.EndedAt
                    : broadcast.EndedAt > broadcast.StartedAt ? broadcast.EndedAt : platform.StartedAt;
                timeline.Add(new(
                    broadcast.Id, platform.Platform, platform.Channel, platform.ChannelId, platform.StreamId,
                    string.IsNullOrWhiteSpace(platform.Title) ? broadcast.Title : platform.Title,
                    broadcast.StartedAt, platform.StartedAt, end));
            }
        }

        return timeline.AsReadOnly();
    }
}

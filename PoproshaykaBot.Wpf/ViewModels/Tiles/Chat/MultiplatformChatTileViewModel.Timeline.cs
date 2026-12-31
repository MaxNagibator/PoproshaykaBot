using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;
using System.Runtime.CompilerServices;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    private sealed record MessagePartition(string Key, string Label, bool IsStream);

    private readonly ConditionalWeakTable<ChatFeedMessageItemViewModel, MessagePartition> _partitions = new();
    private IReadOnlyList<BroadcastTimelineEntry> _knownBroadcasts = [];

    private List<ChatFeedItemViewModel> BuildItemsWithStreamDividers(List<ChatFeedItemViewModel> filtered)
    {
        var todayLocal = DateTime.Now.Date;
        var target = new List<ChatFeedItemViewModel>(filtered.Count + 1);
        var existing = Items.OfType<ChatFeedStreamDividerItemViewModel>().ToDictionary(static d => d.Key, StringComparer.Ordinal);
        var occurrenceByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        string? currentPartitionKey = null;
        var showDividers = false;

        foreach (var item in filtered)
        {
            if (item is ChatFeedMessageItemViewModel msg)
            {
                if (!_partitions.TryGetValue(msg, out var partition))
                {
                    partition = ResolveMessagePartition(msg);
                    _partitions.Add(msg, partition);
                }

                if (!string.Equals(currentPartitionKey, partition.Key, StringComparison.Ordinal))
                {
                    currentPartitionKey = partition.Key;
                    showDividers |= partition.IsStream || msg.TimestampUtc.ToLocalTime().Date != todayLocal;
                    var occurrence = occurrenceByKey.GetValueOrDefault(partition.Key);
                    occurrenceByKey[partition.Key] = occurrence + 1;
                    var key = $"{partition.Key}#{occurrence}";
                    target.Add(existing.TryGetValue(key, out var divider)
                               && string.Equals(divider.Label, partition.Label, StringComparison.Ordinal)
                        ? divider
                        : new ChatFeedStreamDividerItemViewModel(key, partition.Label, partition.IsStream));
                }
            }

            target.Add(item);
        }

        return showDividers ? target : filtered;
    }

    private MessagePartition ResolveMessagePartition(ChatFeedMessageItemViewModel msg)
    {
        if (msg.BroadcastId is { } broadcastId)
        {
            var startLocal = (msg.StreamStartedAtUtc ?? msg.TimestampUtc).ToLocalTime();
            return new($"broadcast:{broadcastId:N}", FormatStreamLabel(startLocal, msg.StreamTitle), true);
        }

        if (!string.IsNullOrWhiteSpace(msg.StreamId))
        {
            var startLocal = (msg.StreamStartedAtUtc ?? msg.TimestampUtc).ToLocalTime();
            return new($"stream:{msg.Platform}:{msg.StreamId}", FormatStreamLabel(startLocal, msg.StreamTitle), true);
        }

        if (MatchKnownBroadcast(msg) is { } match)
        {
            var label = FormatStreamLabel(match.EffectiveStart.ToLocalTime().DateTime, match.Title);
            return new($"broadcast:{match.BroadcastId:N}", label, true);
        }

        if (!string.IsNullOrWhiteSpace(msg.ChatSessionId))
        {
            var local = msg.TimestampUtc.ToLocalTime();
            return new($"session:{msg.Platform}:{msg.ChatSessionId}", $"Эфир {local.ToString("dd.MM", UiCulture.Russian)}", true);
        }

        var localDate = msg.TimestampUtc.ToLocalTime().Date;
        return new($"date:{localDate:yyyy-MM-dd}", localDate.ToString("d MMMM yyyy", UiCulture.Russian), false);
    }

    private BroadcastTimelineEntry? MatchKnownBroadcast(ChatFeedMessageItemViewModel msg)
    {
        var time = new DateTimeOffset(DateTime.SpecifyKind(msg.TimestampUtc, DateTimeKind.Utc));
        var grace = TimeSpan.FromMinutes(5);

        foreach (var stream in _knownBroadcasts)
        {
            if (stream.Platform == msg.Platform
                && stream.EffectiveStart - time <= grace
                && time - stream.EndedAt <= grace
                && ChannelMatchesPlatformRecord(msg, stream))
            {
                return stream;
            }
        }

        return null;
    }

    private static bool ChannelMatchesPlatformRecord(ChatFeedMessageItemViewModel msg, BroadcastTimelineEntry platform)
    {
        if (!string.IsNullOrWhiteSpace(platform.ChannelId) && !string.IsNullOrWhiteSpace(msg.Key.ChannelId))
        {
            return string.Equals(platform.ChannelId, msg.Key.ChannelId, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(platform.Channel) && !string.IsNullOrWhiteSpace(msg.Channel))
        {
            return string.Equals(platform.Channel, msg.Channel, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string FormatStreamLabel(DateTime startLocal, string? title)
    {
        var stamp = startLocal.ToString("dd.MM · HH:mm", UiCulture.Russian);
        var trimmedTitle = title?.Trim();
        return string.IsNullOrEmpty(trimmedTitle)
            ? $"Стрим {stamp}"
            : $"Стрим {stamp} – {trimmedTitle}";
    }
}

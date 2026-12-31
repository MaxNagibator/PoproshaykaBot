using System.Threading.Channels;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Twitch.Chat;

namespace PoproshaykaBot.Core.Chat;

public readonly record struct ChatDeliveryCounts(
    StreamingPlatform Platform, long SkippedBeforeQueue, long Accepted, long Sent, long Failed);

public sealed class ChatDeliveryMetrics
{
    private readonly Lock _sync = new();
    private readonly Dictionary<StreamingPlatform, ChatDeliveryCounts> _counts = [];

    public ChatEnqueueResult RecordSkipped(StreamingPlatform platform, ChatEnqueueResult result)
    {
        lock (_sync)
        {
            var counts = Get(platform);
            _counts[platform] = counts with { SkippedBeforeQueue = counts.SkippedBeforeQueue + 1 };
        }

        return result;
    }

    internal bool TryAccept<T>(StreamingPlatform platform, ChannelWriter<T> writer, T item)
    {
        lock (_sync)
        {
            if (!writer.TryWrite(item))
            {
                return false;
            }

            IncrementAccepted(platform);
            return true;
        }
    }

    internal void RecordAccepted(StreamingPlatform platform)
    {
        lock (_sync)
        {
            IncrementAccepted(platform);
        }
    }

    internal void RecordDelivery(StreamingPlatform platform, ChatDeliveryStatus status)
    {
        lock (_sync)
        {
            var counts = Get(platform);
            _counts[platform] = status == ChatDeliveryStatus.Sent
                ? counts with { Sent = counts.Sent + 1 }
                : counts with { Failed = counts.Failed + 1 };
        }
    }

    public IReadOnlyList<ChatDeliveryCounts> Capture(IEnumerable<StreamingPlatform> platforms)
    {
        lock (_sync)
        {
            return platforms.Concat(_counts.Keys).Distinct().Order().Select(Get).ToArray();
        }
    }

    private void IncrementAccepted(StreamingPlatform platform)
    {
        var counts = Get(platform);
        _counts[platform] = counts with { Accepted = counts.Accepted + 1 };
    }

    private ChatDeliveryCounts Get(StreamingPlatform platform) =>
        _counts.GetValueOrDefault(platform, new(platform, 0, 0, 0, 0));
}

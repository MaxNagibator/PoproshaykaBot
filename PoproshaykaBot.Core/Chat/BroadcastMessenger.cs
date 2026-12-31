using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Twitch.Chat;

namespace PoproshaykaBot.Core.Chat;

public sealed class BroadcastMessenger(
    IChatPlatformRegistry platformRegistry,
    ILogger<BroadcastMessenger> logger,
    ChatDeliveryMetrics? deliveryMetrics = null) : IBroadcastMessenger
{
    public ChatEnqueueResult Send(
        StreamingPlatform platform,
        string text,
        ChatSendCategory category = ChatSendCategory.None, CommandResponseMark? commandResponse = null)
    {
        if (!platformRegistry.TryGet(platform, out var adapter) || !adapter.IsConnected)
        {
            logger.LogDebug("Рассылка на площадку {Platform} пропущена: площадка не подключена", platform);
            return Skip(platform, ChatEnqueueResult.NotConnected);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return Skip(platform, ChatEnqueueResult.EmptyMessage);
        }

        return adapter.Messenger.Send(text, commandResponse, category);
    }

    public BroadcastSendResult Send(
        string text,
        IReadOnlySet<StreamingPlatform> platforms,
        ChatSendCategory category = ChatSendCategory.None)
    {
        ArgumentNullException.ThrowIfNull(platforms);
        return Send(_ => text, platforms, category);
    }

    public BroadcastSendResult SendToConnected(
        string text,
        ChatSendCategory category = ChatSendCategory.None, CommandResponseMark? commandResponse = null)
    {
        return SendCore(_ => text, null, category, trackDelivery: false, commandResponse);
    }

    public BroadcastSendResult Send(
        Func<IChatPlatform, string?> messageFactory,
        IReadOnlySet<StreamingPlatform>? platforms = null,
        ChatSendCategory category = ChatSendCategory.None)
        => SendCore(messageFactory, platforms, category, trackDelivery: false);

    public BroadcastSendResult SendTracked(
        Func<IChatPlatform, string?> messageFactory,
        IReadOnlySet<StreamingPlatform> platforms,
        ChatSendCategory category,
        CommandResponseMark? commandResponse = null)
        => SendCore(messageFactory, platforms, category, trackDelivery: true, commandResponse);

    private BroadcastSendResult SendCore(
        Func<IChatPlatform, string?> messageFactory, IReadOnlySet<StreamingPlatform>? platforms,
        ChatSendCategory category, bool trackDelivery, CommandResponseMark? commandResponse = null)
    {
        ArgumentNullException.ThrowIfNull(messageFactory);

        var results = new Dictionary<StreamingPlatform, ChatEnqueueResult>();
        Dictionary<StreamingPlatform, Task<ChatAccountSendResult>>? deliveries = trackDelivery ? [] : null;
        IReadOnlyCollection<IChatPlatform> targets;

        if (platforms is null)
        {
            targets = platformRegistry.GetConnected();
        }
        else
        {
            var resolved = new List<IChatPlatform>();

            foreach (var platformId in platforms)
            {
                if (!platformRegistry.TryGet(platformId, out var adapter) || !adapter.IsConnected)
                {
                    results[platformId] = Skip(platformId, ChatEnqueueResult.NotConnected);
                    continue;
                }

                resolved.Add(adapter);
            }

            targets = resolved;
        }

        foreach (var adapter in targets)
        {
            var text = messageFactory(adapter);

            if (string.IsNullOrWhiteSpace(text))
            {
                results[adapter.Id] = Skip(adapter.Id, ChatEnqueueResult.EmptyMessage);
                continue;
            }

            if (deliveries is null)
            {
                results[adapter.Id] = adapter.Messenger.Send(text, commandResponse, category);
                continue;
            }

            var receipt = adapter.Messenger.SendTracked(text, category, commandResponse);
            results[adapter.Id] = receipt.EnqueueResult;
            if (receipt.Delivery is { } delivery)
            {
                deliveries.Add(adapter.Id, delivery);
            }
        }

        return new(results) { Deliveries = deliveries };
    }

    private ChatEnqueueResult Skip(StreamingPlatform platform, ChatEnqueueResult result) =>
        deliveryMetrics?.RecordSkipped(platform, result) ?? result;
}

using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Twitch.Chat;

namespace PoproshaykaBot.Core.Chat;

public readonly record struct BroadcastSendResult(
    IReadOnlyDictionary<StreamingPlatform, ChatEnqueueResult> PerPlatform)
{
    public IReadOnlyDictionary<StreamingPlatform, Task<ChatAccountSendResult>>? Deliveries { get; init; }

    public bool AnyQueued => PerPlatform.Values.Any(x => x == ChatEnqueueResult.Queued);

    public ChatEnqueueResult FirstRefusalOr(ChatEnqueueResult fallback = ChatEnqueueResult.NotConnected)
    {
        foreach (var result in PerPlatform.Values)
        {
            if (result != ChatEnqueueResult.Queued)
            {
                return result;
            }
        }

        return PerPlatform.Count > 0 ? ChatEnqueueResult.Queued : fallback;
    }
}

public interface IBroadcastMessenger
{
    ChatEnqueueResult Send(
        StreamingPlatform platform,
        string text,
        ChatSendCategory category = ChatSendCategory.None, CommandResponseMark? commandResponse = null);

    BroadcastSendResult Send(
        string text,
        IReadOnlySet<StreamingPlatform> platforms,
        ChatSendCategory category = ChatSendCategory.None);

    BroadcastSendResult SendToConnected(
        string text,
        ChatSendCategory category = ChatSendCategory.None, CommandResponseMark? commandResponse = null);

    BroadcastSendResult Send(
        Func<IChatPlatform, string?> messageFactory,
        IReadOnlySet<StreamingPlatform>? platforms = null,
        ChatSendCategory category = ChatSendCategory.None);

    BroadcastSendResult SendTracked(
        Func<IChatPlatform, string?> messageFactory,
        IReadOnlySet<StreamingPlatform> platforms,
        ChatSendCategory category,
        CommandResponseMark? commandResponse = null) => Send(messageFactory, platforms, category);
}

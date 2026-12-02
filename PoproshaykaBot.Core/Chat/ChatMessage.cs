using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Chat;

public sealed record ChatMessage(
    StreamingPlatform Platform,
    string Channel,
    string Id,
    string UserId,
    string Username,
    string DisplayName,
    string Message,
    IReadOnlyList<(string SetId, string BadgeId)> Badges,
    IReadOnlyList<EmoteOccurrence> Emotes,
    bool IsBroadcaster,
    bool IsModerator,
    bool IsVip,
    bool IsSubscriber,
    bool IsBot = false,
    string Color = "",
    string ChannelId = "",
    string? ChatSessionId = null,
    ChatOrigin? Origin = null,
    string? AvatarUrl = null,
    string? MembershipBadgeImageUrl = null,
    ChatReply? Reply = null,
    string? ActivityLabel = null,
    bool IsStandaloneActivity = false,
    string? ActivePollId = null);

public sealed record EmoteOccurrence(string EmoteId, string Name, int StartIndex, int EndIndex, string? ImageUrl = null);

public sealed record ChatReply(string ParentMessageId, string ParentName, string ParentText, string ThreadMessageId);

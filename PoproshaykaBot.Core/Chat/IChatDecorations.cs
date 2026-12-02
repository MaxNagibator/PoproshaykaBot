namespace PoproshaykaBot.Core.Chat;

public interface IChatDecorations
{
    List<EmoteInfo> ExtractEmotes(ChatMessage chatMessage, int emoteSizePixels);

    IEnumerable<string> GetEmoteNames(string channelId) => [];

    Dictionary<string, string> ExtractBadgeUrls(IReadOnlyList<(string SetId, string BadgeId)> badges, int badgeSizePixels);

    Dictionary<string, string> ExtractBadgeUrls(IReadOnlyList<(string SetId, string BadgeId)> badges, int badgeSizePixels, string? channelId) =>
        ExtractBadgeUrls(badges, badgeSizePixels);
}

public sealed class NullChatDecorations : IChatDecorations
{
    public static readonly NullChatDecorations Instance = new();

    private NullChatDecorations()
    {
    }

    public List<EmoteInfo> ExtractEmotes(ChatMessage chatMessage, int emoteSizePixels) => [];

    public Dictionary<string, string> ExtractBadgeUrls(IReadOnlyList<(string SetId, string BadgeId)> badges, int badgeSizePixels) => [];
}

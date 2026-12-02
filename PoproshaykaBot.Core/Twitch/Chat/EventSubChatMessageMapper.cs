using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using System.Text.Json;

namespace PoproshaykaBot.Core.Twitch.Chat;

public static class EventSubChatMessageMapper
{
    public static ChatMessage Map(JsonElement payload, string? botUserId = null)
    {
        if (!payload.TryGetProperty("event", out var evt))
        {
            throw new ArgumentException("Payload не содержит поле 'event'", nameof(payload));
        }

        var channel = GetString(evt, "broadcaster_user_login");
        var channelId = GetString(evt, "broadcaster_user_id");
        var messageId = GetString(evt, "message_id");
        var userId = GetString(evt, "chatter_user_id");
        var username = GetString(evt, "chatter_user_login");
        var displayName = GetString(evt, "chatter_user_name");
        var color = NormalizeColor(GetString(evt, "color"));

        var messageText = evt.TryGetProperty("message", out var msgEl)
                          && msgEl.TryGetProperty("text", out var textEl)
            ? textEl.GetString() ?? string.Empty
            : string.Empty;

        var (badges, isBroadcaster, isModerator, isVip, isSubscriber) = ExtractBadges(evt);
        var emotes = ExtractEmotes(evt);

        var isBot = !string.IsNullOrEmpty(botUserId)
                    && !string.IsNullOrEmpty(userId)
                    && string.Equals(userId, botUserId, StringComparison.Ordinal);

        return new(StreamingPlatform.Twitch,
            channel,
            messageId,
            userId,
            username,
            displayName,
            messageText,
            badges,
            emotes,
            isBroadcaster,
            isModerator,
            isVip,
            isSubscriber,
            isBot,
            color,
            channelId,
            Reply: ReadReply(evt));
    }

    private static ChatReply? ReadReply(JsonElement evt)
    {
        if (!evt.TryGetProperty("reply", out var reply) || reply.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var parentId = GetString(reply, "parent_message_id");
        if (string.IsNullOrWhiteSpace(parentId))
        {
            return null;
        }

        var threadId = GetString(reply, "thread_message_id");
        return new(parentId, GetString(reply, "parent_user_name"), GetString(reply, "parent_message_body"),
            string.IsNullOrWhiteSpace(threadId) ? parentId : threadId);
    }

    private static string NormalizeColor(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();

        if (trimmed is not ['#', _, _, _, _, _, _])
        {
            return string.Empty;
        }

        for (var i = 1; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];

            if (ch is (< '0' or > '9') and (< 'a' or > 'f') and (< 'A' or > 'F'))
            {
                return string.Empty;
            }
        }

        return trimmed;
    }

    private static (IReadOnlyList<(string SetId, string BadgeId)> Badges,
        bool IsBroadcaster, bool IsModerator, bool IsVip, bool IsSubscriber)
        ExtractBadges(JsonElement evt)
    {
        var badges = new List<(string SetId, string BadgeId)>();
        var isBroadcaster = false;
        var isModerator = false;
        var isVip = false;
        var isSubscriber = false;

        if (!evt.TryGetProperty("badges", out var badgesEl) || badgesEl.ValueKind != JsonValueKind.Array)
        {
            return (badges, isBroadcaster, isModerator, isVip, isSubscriber);
        }

        foreach (var badge in badgesEl.EnumerateArray())
        {
            var setId = badge.TryGetProperty("set_id", out var setIdEl) ? setIdEl.GetString() ?? "" : "";
            var badgeId = badge.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";

            badges.Add((setId, badgeId));

            switch (setId)
            {
                case "broadcaster":
                    isBroadcaster = true;
                    break;

                case "moderator":
                    isModerator = true;
                    break;

                case "vip":
                    isVip = true;
                    break;

                case "subscriber" or "founder":
                    isSubscriber = true;
                    break;
            }
        }

        return (badges, isBroadcaster, isModerator, isVip, isSubscriber);
    }

    private static IReadOnlyList<EmoteOccurrence> ExtractEmotes(JsonElement evt)
    {
        var emotes = new List<EmoteOccurrence>();

        if (!evt.TryGetProperty("message", out var msgEl)
            || !msgEl.TryGetProperty("fragments", out var fragmentsEl)
            || fragmentsEl.ValueKind != JsonValueKind.Array)
        {
            return emotes;
        }

        var textOffset = 0;

        foreach (var fragment in fragmentsEl.EnumerateArray())
        {
            var type = fragment.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
            var fragmentText = fragment.TryGetProperty("text", out var textEl) ? textEl.GetString() ?? "" : "";

            if (string.Equals(type, "emote", StringComparison.Ordinal)
                && fragment.TryGetProperty("emote", out var emoteEl)
                && emoteEl.ValueKind == JsonValueKind.Object)
            {
                var emoteId = emoteEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var startIndex = textOffset;
                var endIndex = textOffset + fragmentText.Length - 1;

                emotes.Add(new(emoteId, fragmentText, startIndex, endIndex));
            }

            textOffset += fragmentText.Length;
        }

        return emotes;
    }

    private static string GetString(JsonElement el, string propertyName)
    {
        return el.TryGetProperty(propertyName, out var prop) ? prop.GetString() ?? string.Empty : string.Empty;
    }
}

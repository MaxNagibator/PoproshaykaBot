using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using System.Text;

namespace PoproshaykaBot.Core.YouTube.Chat;

internal enum YouTubeChatMapKind
{
    None = 0,
    ChatMessage = 1,
    IgnoredControlEvent = 2,
}

internal sealed record YouTubeChatMapResult(
    YouTubeChatMapKind Kind,
    ChatMessage? Message = null,
    string? DiagnosticEventType = null);

internal sealed class YouTubeChatMessageMapper(IYouTubeSentMessageTracker? sentMessageTracker = null)
{
    private readonly IYouTubeSentMessageTracker _sentMessageTracker =
        sentMessageTracker ?? NullYouTubeSentMessageTracker.Instance;

    public YouTubeChatMapResult Map(
        YouTubeLiveChatItem item,
        string channel,
        string? botChannelId,
        string? broadcasterChannelId,
        string? liveChatId = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        var activityLabel = ReadActivityLabel(item);
        if (item.Kind != YouTubeLiveChatItemKind.TextMessage && activityLabel is null)
        {
            return new(
                YouTubeChatMapKind.IgnoredControlEvent,
                DiagnosticEventType: item.RawEventType);
        }

        if (string.IsNullOrWhiteSpace(item.Author.ChannelId) && activityLabel is null)
        {
            return new(YouTubeChatMapKind.IgnoredControlEvent, DiagnosticEventType: "missingAuthorChannelId");
        }

        var rawText = item.Kind switch
        {
            YouTubeLiveChatItemKind.Poll when item.Poll is { } poll => FormatPoll(poll),
            YouTubeLiveChatItemKind.SuperSticker => FirstText(item.Monetary?.StickerAltText, item.DisplayMessage),
            YouTubeLiveChatItemKind.Gift => FirstText(item.MessageText, item.Monetary?.StickerAltText, item.DisplayMessage),
            YouTubeLiveChatItemKind.NewSponsor or YouTubeLiveChatItemKind.MembershipGifting or YouTubeLiveChatItemKind.GiftMembershipReceived =>
                FirstText(item.Membership?.HeaderText, item.Membership?.LevelName, item.DisplayMessage),
            _ => FirstText(item.MessageText, item.DisplayMessage),
        };

        var normalizedText = NormalizeMessageText(rawText);

        if (string.IsNullOrEmpty(normalizedText) && activityLabel is null)
        {
            return new(YouTubeChatMapKind.IgnoredControlEvent, DiagnosticEventType: "emptyTextMessage");
        }

        var displayName = string.IsNullOrWhiteSpace(item.Author.DisplayName)
            ? FirstText(item.Author.ChannelId, "YouTube") ?? "YouTube"
            : item.Author.DisplayName.Trim();

        var username = NormalizeUsername(displayName);
        var badges = BuildBadges(item.Author);

        var isDedicatedBot = !string.IsNullOrWhiteSpace(botChannelId)
            && !string.Equals(botChannelId, broadcasterChannelId, StringComparison.Ordinal);

        var isBot = _sentMessageTracker.Contains(item.Id, liveChatId)
            || (isDedicatedBot
                && !item.Author.IsChatOwner
                && string.Equals(item.Author.ChannelId, botChannelId, StringComparison.Ordinal));

        var resolvedChannelId = string.IsNullOrWhiteSpace(broadcasterChannelId)
            ? item.Author.ChannelId
            : broadcasterChannelId.Trim();

        var message = new ChatMessage(
            StreamingPlatform.YouTube,
            channel,
            item.FeedId,
            item.Author.ChannelId,
            username,
            displayName,
            normalizedText,
            badges,
            BuildEmotes(item.Runs, normalizedText),
            item.Author.IsChatOwner,
            item.Author.IsChatModerator,
            false,
            item.Author.IsChatSponsor,
            isBot,
            ChannelId: resolvedChannelId,
            ChatSessionId: liveChatId,
            AvatarUrl: item.Author.AvatarUrl,
            MembershipBadgeImageUrl: item.Author.MembershipBadgeImageUrl,
            ActivityLabel: activityLabel,
            IsStandaloneActivity: activityLabel is not null,
            ActivePollId: item.Poll is { IsClosed: false } ? item.Id : null);

        return new(YouTubeChatMapKind.ChatMessage, message);
    }

    internal static string NormalizeMessageText(string? rawText) => CleanMessageText(rawText).Trim();

    private static string CleanMessageText(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(rawText.Length);

        foreach (var ch in rawText)
        {
            if (ch == '\r')
            {
                continue;
            }

            if (ch == '\n')
            {
                builder.Append(' ');
                continue;
            }

            if (ch < ' ' && ch != '\t')
            {
                continue;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static IReadOnlyList<EmoteOccurrence> BuildEmotes(IReadOnlyList<YouTubeChatRun>? runs, string normalizedText)
    {
        if (runs is null || !runs.Any(static run => run.Kind == YouTubeChatRunKind.Emoji && !string.IsNullOrWhiteSpace(run.ImageUrl)))
        {
            return [];
        }

        var parts = runs.Select(run => CleanMessageText(run.Text)).ToArray();
        var untrimmed = string.Concat(parts);
        if (!string.Equals(untrimmed.Trim(), normalizedText, StringComparison.Ordinal))
        {
            return [];
        }

        var offset = untrimmed.TrimStart().Length - untrimmed.Length;
        var emotes = new List<EmoteOccurrence>();
        for (var index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            var text = parts[index];
            if (run.Kind == YouTubeChatRunKind.Emoji && run.ImageUrl is { Length: > 0 } url && text.Length > 0
                && offset >= 0 && offset + text.Length <= normalizedText.Length)
            {
                emotes.Add(new(run.EmojiId ?? text, text, offset, offset + text.Length - 1, url));
            }

            offset += text.Length;
        }

        return emotes;
    }

    private static string? ReadActivityLabel(YouTubeLiveChatItem item)
    {
        var label = item.Kind switch
        {
            YouTubeLiveChatItemKind.SuperChat => "Super Chat",
            YouTubeLiveChatItemKind.SuperSticker => "Super Sticker",
            YouTubeLiveChatItemKind.FanFunding => "Поддержка канала",
            YouTubeLiveChatItemKind.NewSponsor when item.Membership?.EventKind == YouTubeMembershipEventKind.Upgraded => "Новый уровень участника",
            YouTubeLiveChatItemKind.NewSponsor => "Новый участник",
            YouTubeLiveChatItemKind.MemberMilestoneChat => "Стаж участия",
            YouTubeLiveChatItemKind.MembershipGifting => "Подарочные подписки",
            YouTubeLiveChatItemKind.GiftMembershipReceived => "Получена подписка в подарок",
            YouTubeLiveChatItemKind.Gift => "Подарок",
            YouTubeLiveChatItemKind.Poll when item.Poll is { IsClosed: true } => "Опрос завершён",
            YouTubeLiveChatItemKind.Poll when item.Poll is not null => "Опрос YouTube",
            _ => null,
        };

        if (label is null)
        {
            return null;
        }

        return FirstText(item.Monetary?.AmountDisplayString,
            item.Membership?.GiftCount is > 0 and var count ? count.ToString(System.Globalization.CultureInfo.CurrentCulture) : null,
            item.Membership?.MilestoneMonths is > 0 and var months ? $"{months} мес." : null)
            is { } detail
            ? $"{label} · {detail}"
            : item.Monetary?.JewelsAmount is > 0 and var jewels ? $"{label} · {jewels} Jewels" : label;
    }

    private static string? FirstText(string? first, string? second, string? third = null) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim() :
        !string.IsNullOrWhiteSpace(second) ? second.Trim() : third?.Trim();

    private static string FormatPoll(YouTubeLiveChatPoll poll)
    {
        var options = poll.Options.Where(option => !string.IsNullOrWhiteSpace(option.Text))
            .Select(option => poll.IsClosed == true && option.Tally is { } votes ? $"{option.Text} ({votes})" : option.Text);
        return $"{poll.Question} · {string.Join(" / ", options)}";
    }

    private static string NormalizeUsername(string displayName)
    {
        if (displayName.StartsWith('@') && !displayName.Contains(' ', StringComparison.Ordinal))
        {
            var stripped = displayName[1..].Trim();
            return string.IsNullOrEmpty(stripped) ? displayName : stripped;
        }

        return displayName;
    }

    private static IReadOnlyList<(string SetId, string BadgeId)> BuildBadges(YouTubeLiveChatAuthor author)
    {
        var badges = new List<(string, string)>(3);

        if (author.IsChatOwner)
        {
            badges.Add(("broadcaster", "1"));
        }

        if (author.IsChatModerator)
        {
            badges.Add(("moderator", "1"));
        }

        if (author.IsChatSponsor)
        {
            badges.Add(("subscriber", "1"));
        }

        if (author.IsVerified)
        {
            badges.Add(("verified", "1"));
        }

        return badges;
    }
}

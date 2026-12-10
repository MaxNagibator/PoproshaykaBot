using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Server.Images;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Users;

namespace PoproshaykaBot.Core.Server;

public static class DtoMapper
{
    public static object ToServerMessage(ChatMessageData chatMessage, ObsChatSettings obsChatSettings, UserRank? rank = null)
    {
        var images = MessageImagePolicy.BuildImages(chatMessage, obsChatSettings);

        return new
        {
            messageId = chatMessage.MessageId,
            userId = chatMessage.UserId,
            platform = chatMessage.Platform.ToString(),
            channelId = chatMessage.ChannelId,
            chatSessionId = chatMessage.ChatSessionId ?? string.Empty,
            isHistory = chatMessage.IsHistorical,
            username = chatMessage.DisplayName,
            displayName = chatMessage.DisplayName,
            message = chatMessage.Message,
            timestamp = chatMessage.Timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            messageType = chatMessage.MessageType.ToString(),
            isFirstTime = chatMessage.IsFirstTime,
            status = chatMessage.Status,
            color = chatMessage.Color,
            rank = rank is null
                ? null
                : new
                {
                    emoji = rank.Emoji,
                    name = rank.Name,
                    tier = rank.Tier,
                },
            emotes = chatMessage.Emotes.Select(e => new
                {
                    id = e.Id,
                    name = e.Name,
                    imageUrl = e.ImageUrl,
                    startIndex = e.StartIndex,
                    endIndex = e.EndIndex,
                })
                .ToArray(),
            badges = chatMessage.Badges.Select(b => new
                {
                    type = b.Key,
                    version = b.Value,
                    imageUrl = chatMessage.BadgeUrls.GetValueOrDefault($"{b.Key}/{b.Value}", ""),
                })
                .ToArray(),
            overlayImage = chatMessage.IsBot && chatMessage.CommandResponse is { Image: { } image } mark
                && mark.Target.GoesToOverlay() && !mark.Target.WhispersToCaller() && OverlayImageStore.IsId(image.ImageId) && image.PublicationId != Guid.Empty
                ? new { id = image.ImageId, publication = image.PublicationId.ToString("N") } : null,
            images = images.Select(i => i.Url).ToArray(),
            imageLinks = images.Select(i => new
                {
                    startIndex = i.StartIndex,
                    endIndex = i.EndIndex,
                })
                .ToArray(),
        };
    }
}

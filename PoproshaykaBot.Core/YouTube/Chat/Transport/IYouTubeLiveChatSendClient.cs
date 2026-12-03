using PoproshaykaBot.Core.YouTube.Quota;

namespace PoproshaykaBot.Core.YouTube.Chat.Transport;

using PoproshaykaBot.Core.Platforms.Auth;

internal readonly record struct YouTubeInsertMessageResult(
    string MessageId,
    DateTimeOffset? PublishedAtUtc);

internal interface IYouTubeLiveChatSendClient
{
    Task<YouTubeInsertMessageResult> InsertMessageAsync(
        string liveChatId,
        string messageText,
        YouTubeQuotaPriority priority,
        CancellationToken cancellationToken);

    Task<YouTubeInsertMessageResult> InsertMessageAsAsync(
        string liveChatId, string messageText, YouTubeQuotaPriority priority, PlatformAuthRole role,
        CancellationToken cancellationToken) =>
        role == PlatformAuthRole.Bot
            ? InsertMessageAsync(liveChatId, messageText, priority, cancellationToken)
            : Task.FromException<YouTubeInsertMessageResult>(new NotSupportedException());
}

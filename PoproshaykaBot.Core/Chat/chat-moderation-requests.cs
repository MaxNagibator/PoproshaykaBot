using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat.History;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Twitch.Helix;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Net.Http.Json;

namespace PoproshaykaBot.Core.Chat;

public enum ChatModerationRequestKind
{
    None = 0,
    Delete = 1,
    Timeout = 2,
    Ban = 3,
}

public enum ChatModerationOutcome
{
    None = 0,
    Confirmed = 1,
    Unavailable = 2,
    Denied = 3,
    QuotaExhausted = 4,
}

public sealed record ChatModerationTarget(ChannelKey Channel, string Label, string? ChatSessionId, string UserId, string MessageId);

public sealed class ChatModerationRequests(
    ChannelCatalogStore catalog,
    PlatformChannelRegistry channels,
    ITargetChannelProvider targetProvider,
    TwitchChannelAuthorization twitchAuthorization,
    [FromKeyedServices(TwitchEndpoints.HelixBotClient)] ITwitchHelixClient twitchBot,
    [FromKeyedServices(TwitchEndpoints.HelixBroadcasterClient)] ITwitchHelixClient twitchBroadcaster,
    IYouTubeActiveBroadcastSource youtubeBroadcast,
    YouTubeAccountsStore youtubeAccounts,
    IYouTubeQuotaGovernor quota,
    IHttpClientFactory clients,
    IEventBus events,
    TimeProvider time,
    ILogger<ChatModerationRequests> logger)
{
    public const int TimeoutSeconds = 600;

    public bool CanApply(ChatModerationTarget target, ChatModerationRequestKind kind) => FindActor(target, kind) is not null;

    public async Task<ChatModerationOutcome> ApplyAsync(ChatModerationTarget target, ChatModerationRequestKind kind,
        CancellationToken cancellationToken)
    {
        if (FindActor(target, kind) is not { } actor)
        {
            return ChatModerationOutcome.Unavailable;
        }

        ChatModerationOutcome outcome;
        using (PlatformAuthRequestOptions.UseContext(actor.ContextId, actor.AccountId))
        {
            try
            {
                outcome = target.Channel.Platform == StreamingPlatform.Twitch
                    ? await ApplyTwitchAsync(target, kind, actor, cancellationToken).ConfigureAwait(false)
                    : await ApplyYouTubeAsync(target, kind, actor, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or HelixRequestException)
            {
                logger.LogWarning(ex, "Операция модерации {Action} на {Platform} отклонена", kind, target.Channel.Platform);
                return ChatModerationOutcome.Denied;
            }
        }

        if (outcome == ChatModerationOutcome.Confirmed)
        {
            var scope = new ChatHistoryScope(target.Channel.Platform, target.Channel.ChannelId, target.ChatSessionId, target.Label);
            var action = kind == ChatModerationRequestKind.Delete
                ? new ChatModerationAction(ChatModerationActionKind.MessageDeleted, target.MessageId, null, time.GetUtcNow())
                : new ChatModerationAction(ChatModerationActionKind.AuthorMessagesDeleted, null, target.UserId, time.GetUtcNow());
            await events.PublishAsync(new RawChatModerationReceived(scope, action), CancellationToken.None).ConfigureAwait(false);
        }

        return outcome;
    }

    private ChatSenderAccount? FindActor(ChatModerationTarget target, ChatModerationRequestKind kind)
    {
        if (!targetProvider.Current.IsSendingAllowed
            || kind is not (ChatModerationRequestKind.Delete or ChatModerationRequestKind.Timeout or ChatModerationRequestKind.Ban)
            || string.IsNullOrWhiteSpace(target.UserId)
            || (kind == ChatModerationRequestKind.Delete && string.IsNullOrWhiteSpace(target.MessageId))
            || (kind != ChatModerationRequestKind.Delete && target.UserId == target.Channel.ChannelId)
            || catalog.GetActiveChannel(target.Channel.Platform) is not { } channel
            || channel.Key != target.Channel)
        {
            return null;
        }

        foreach (var role in new[] { PlatformAuthRole.Broadcaster, PlatformAuthRole.Bot })
        {
            if (channel.GetAccountAssignment(role) is not { IsVerified: true } assignment
                || assignment.Account.AccountId != target.Channel.ChannelId)
            {
                continue;
            }

            var actor = new ChatSenderAccount(assignment.Account.AccountId, role, assignment.ContextId);
            if (target.Channel.Platform == StreamingPlatform.Twitch && CanModerateTwitch(target.Channel, actor, kind)
                || target.Channel.Platform == StreamingPlatform.YouTube && CanModerateYouTube(target, actor))
            {
                return actor;
            }
        }

        return null;
    }

    private bool CanModerateTwitch(ChannelKey channel, ChatSenderAccount actor, ChatModerationRequestKind kind)
    {
        var scope = kind == ChatModerationRequestKind.Delete ? TwitchScopes.ModeratorManageChatMessages : TwitchScopes.ModeratorManageBannedUsers;
        return channels.GetBinding(StreamingPlatform.Twitch)?.Key == channel
            && twitchAuthorization.TryGetAccount(actor.Role, out var context, out var settings)
            && context == actor.ContextId && settings.UserId == actor.AccountId
            && TwitchScopes.HasUsableAuthorization(actor.Role, settings)
            && TwitchScopes.IsGranted(settings, scope);
    }

    private bool CanModerateYouTube(ChatModerationTarget target, ChatSenderAccount actor) =>
        youtubeBroadcast.CurrentBroadcast is { LiveChatId.Length: > 0 } broadcast
        && broadcast.ChannelId == target.Channel.ChannelId && broadcast.LiveChatId == target.ChatSessionId
        && youtubeAccounts.TryLoadContext(actor.Role, actor.ContextId, out var settings) && settings is not null
        && settings.ChannelId == actor.AccountId && YouTubeScopes.IsGranted(settings, YouTubeScopes.ForceSsl)
        && PlatformAuthRoles.HasCredentials(settings.AccessToken, settings.RefreshToken);

    private async Task<ChatModerationOutcome> ApplyTwitchAsync(
        ChatModerationTarget target, ChatModerationRequestKind kind, ChatSenderAccount actor, CancellationToken ct)
    {
        var client = actor.Role == PlatformAuthRole.Broadcaster ? twitchBroadcaster : twitchBot;
        if (kind == ChatModerationRequestKind.Delete)
        {
            await client.DeleteChatMessageAsync(target.Channel.ChannelId, actor.AccountId, target.MessageId, ct).ConfigureAwait(false);
        }
        else
        {
            await client.BanChatUserAsync(target.Channel.ChannelId, actor.AccountId, target.UserId,
                kind == ChatModerationRequestKind.Timeout ? TimeoutSeconds : null, ct).ConfigureAwait(false);
        }

        return ChatModerationOutcome.Confirmed;
    }

    private async Task<ChatModerationOutcome> ApplyYouTubeAsync(
        ChatModerationTarget target, ChatModerationRequestKind kind, ChatSenderAccount actor, CancellationToken ct)
    {
        var delete = kind == ChatModerationRequestKind.Delete;
        var cost = delete ? YouTubeQuotaCosts.ChatDeleteUnits : YouTubeQuotaCosts.ChatBanUnits;
        if (!quota.TryReserve(actor.Role, YouTubeQuotaPriority.CommandReply, cost, out var lease, YouTubeQuotaCategory.ChatSend))
        {
            return ChatModerationOutcome.QuotaExhausted;
        }

        using (lease)
        using (var client = clients.CreateClient(actor.Role == PlatformAuthRole.Broadcaster
                   ? YouTubeEndpoints.BroadcasterApiHttpClient : YouTubeEndpoints.BotApiHttpClient))
        using (var request = delete
            ? new HttpRequestMessage(HttpMethod.Delete, $"youtube/v3/liveChat/messages?id={Uri.EscapeDataString(target.MessageId)}")
            : CreateYouTubeBan(target, kind))
        {
            try
            {
                using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return ChatModerationOutcome.Confirmed;
                }

                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (YouTubeErrorClassifier.FromHttpResponse(response.StatusCode, body, "модерация чата").Kind == YouTubeApiErrorKind.QuotaExceeded)
                {
                    quota.MarkExhaustedFromServer(actor.Role);
                    return ChatModerationOutcome.QuotaExhausted;
                }

                logger.LogWarning("Операция модерации YouTube {Action} отклонена, HTTP {Status}", kind, (int)response.StatusCode);
                return ChatModerationOutcome.Denied;
            }
            finally
            {
                lease.Commit();
            }
        }
    }

    private static HttpRequestMessage CreateYouTubeBan(ChatModerationTarget target, ChatModerationRequestKind kind)
    {
        var temporary = kind == ChatModerationRequestKind.Timeout;
        var snippet = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["liveChatId"] = target.ChatSessionId,
            ["type"] = temporary ? "temporary" : "permanent",
            ["bannedUserDetails"] = new { channelId = target.UserId },
        };
        if (temporary)
        {
            snippet["banDurationSeconds"] = TimeoutSeconds;
        }

        return new(HttpMethod.Post, "youtube/v3/liveChat/bans?part=snippet") { Content = JsonContent.Create(new { snippet }) };
    }
}

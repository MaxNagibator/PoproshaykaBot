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
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Net.Http.Json;
using System.Text.Json;

namespace PoproshaykaBot.Core.Chat;

public enum ChatModerationRequestKind
{
    None = 0,
    Delete = 1,
    Timeout = 2,
    Ban = 3,
    Pin = 4,
    Unpin = 5,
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

public sealed record YouTubePollTarget(ChannelKey Channel, string Label, string LiveChatId);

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
    private readonly YouTubeWriteGuard _youtubeWrites = new(quota);

    public bool CanApply(ChatModerationTarget target, ChatModerationRequestKind kind) => FindActor(target, kind) is not null;

    public async Task<ChatModerationOutcome> ApplyAsync(ChatModerationTarget target, ChatModerationRequestKind kind,
        CancellationToken cancellationToken)
    {
        if (FindActor(target, kind) is not { } actor)
        {
            return ChatModerationOutcome.Unavailable;
        }

        if (target.Channel.Platform == StreamingPlatform.YouTube)
        {
            var delete = kind == ChatModerationRequestKind.Delete;
            return await _youtubeWrites.RunAsync(
                new(actor, target.ChatSessionId!, kind.ToString(), delete ? target.MessageId : target.UserId), delete,
                () => ApplyVerifiedAsync(target, kind, actor, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        return await ApplyVerifiedAsync(target, kind, actor, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChatModerationOutcome> ApplyVerifiedAsync(ChatModerationTarget target, ChatModerationRequestKind kind,
        ChatSenderAccount actor, CancellationToken cancellationToken)
    {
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

        if (outcome == ChatModerationOutcome.Confirmed
            && kind is ChatModerationRequestKind.Delete or ChatModerationRequestKind.Timeout or ChatModerationRequestKind.Ban)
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
        var requiresMessage = kind is ChatModerationRequestKind.Delete or ChatModerationRequestKind.Pin or ChatModerationRequestKind.Unpin;
        if (requiresMessage ? string.IsNullOrWhiteSpace(target.MessageId) || string.IsNullOrWhiteSpace(target.UserId)
            : kind is not (ChatModerationRequestKind.Timeout or ChatModerationRequestKind.Ban)
                || string.IsNullOrWhiteSpace(target.UserId) || target.UserId == target.Channel.ChannelId)
        {
            return null;
        }

        return target.Channel.Platform switch
        {
            StreamingPlatform.Twitch => FindTwitchOwner(target.Channel,
                [requiresMessage ? TwitchScopes.ModeratorManageChatMessages : TwitchScopes.ModeratorManageBannedUsers]),
            StreamingPlatform.YouTube when kind is not (ChatModerationRequestKind.Pin or ChatModerationRequestKind.Unpin)
                => FindOwner(target.Channel, actor => CanModerateYouTube(target.Channel, target.ChatSessionId, actor)),
            _ => null,
        };
    }

    private ChatSenderAccount? FindOwner(ChannelKey key, Predicate<ChatSenderAccount> isAuthorized)
    {
        if (!targetProvider.Current.IsSendingAllowed || catalog.GetActiveChannel(key.Platform) is not { } channel
            || channel.Key != key)
        {
            return null;
        }

        foreach (var role in new[] { PlatformAuthRole.Broadcaster, PlatformAuthRole.Bot })
        {
            if (channel.GetAccountAssignment(role) is not { IsVerified: true } assignment
                || assignment.Account.AccountId != key.ChannelId)
            {
                continue;
            }

            var actor = new ChatSenderAccount(assignment.Account.AccountId, role, assignment.ContextId);
            if (isAuthorized(actor))
            {
                return actor;
            }
        }

        return null;
    }

    private ChatSenderAccount? FindTwitchOwner(ChannelKey channel, IReadOnlyList<string> scopes) =>
        channels.GetBinding(StreamingPlatform.Twitch)?.Key == channel ? FindOwner(channel, actor =>
            twitchAuthorization.TryGetAccount(actor.Role, out var context, out var settings)
            && context == actor.ContextId && settings.UserId == actor.AccountId
            && TwitchScopes.HasUsableAuthorization(actor.Role, settings)
            && (scopes.Count == 0 || scopes.Any(scope => TwitchScopes.IsGranted(settings, scope)))) : null;

    private bool CanModerateYouTube(ChannelKey channel, string? liveChatId, ChatSenderAccount actor) =>
        youtubeBroadcast.CurrentBroadcast is { LiveChatId.Length: > 0 } broadcast
        && broadcast.ChannelId == channel.ChannelId && broadcast.LiveChatId == liveChatId
        && youtubeAccounts.TryLoadContext(actor.Role, actor.ContextId, out var settings) && settings is not null
        && settings.ChannelId == actor.AccountId && YouTubeScopes.IsGranted(settings, YouTubeScopes.ForceSsl)
        && PlatformAuthRoles.HasCredentials(settings.AccessToken, settings.RefreshToken);

    private async Task<ChatModerationOutcome> ApplyTwitchAsync(
        ChatModerationTarget target, ChatModerationRequestKind kind, ChatSenderAccount actor, CancellationToken ct)
    {
        var client = GetTwitchClient(actor);
        switch (kind)
        {
            case ChatModerationRequestKind.Pin or ChatModerationRequestKind.Unpin:
                await client.SetChatPinAsync(target.Channel.ChannelId, actor.AccountId, target.MessageId,
                    kind == ChatModerationRequestKind.Pin, ct).ConfigureAwait(false);
                break;
            case ChatModerationRequestKind.Delete:
                await client.DeleteChatMessageAsync(target.Channel.ChannelId, actor.AccountId, target.MessageId, ct).ConfigureAwait(false);
                break;
            default:
                await client.BanChatUserAsync(target.Channel.ChannelId, actor.AccountId, target.UserId,
                    kind == ChatModerationRequestKind.Timeout ? TimeoutSeconds : null, ct).ConfigureAwait(false);
                break;
        }

        return ChatModerationOutcome.Confirmed;
    }

    public Task<HelixChatSettings?> GetTwitchChatSettingsAsync(ChannelKey channel, CancellationToken ct) =>
        ForTwitchOwnerAsync(channel, [], (client, _) => client.GetChatSettingsAsync(channel.ChannelId, ct));

    public Task<HelixChatSettings?> SetTwitchChatModeAsync(ChannelKey channel, HelixChatMode mode, bool enabled, CancellationToken ct) =>
        ForTwitchOwnerAsync(channel, [TwitchScopes.ModeratorManageChatSettings],
            (client, actorId) => client.UpdateChatModeAsync(channel.ChannelId, actorId, mode, enabled, ct));

    public Task<HelixAutoModSettings?> GetTwitchAutoModAsync(ChannelKey channel, CancellationToken ct) =>
        ForTwitchOwnerAsync(channel, [TwitchScopes.ModeratorReadAutoModSettings, TwitchScopes.ModeratorManageAutoModSettings],
            (client, actorId) => client.GetAutoModSettingsAsync(channel.ChannelId, actorId, ct));

    public Task<HelixPredictionSummary?> GetTwitchPredictionAsync(ChannelKey channel, CancellationToken ct) =>
        ForTwitchOwnerAsync(channel, [TwitchScopes.ChannelReadPredictions, TwitchScopes.ChannelManagePredictions],
            (client, _) => client.GetLatestPredictionAsync(channel.ChannelId, ct));

    private async Task<T?> ForTwitchOwnerAsync<T>(ChannelKey channel, IReadOnlyList<string> scopes,
        Func<ITwitchHelixClient, string, Task<T?>> call) where T : class
    {
        if (FindTwitchOwner(channel, scopes) is not { } actor)
        {
            return null;
        }

        using var _ = PlatformAuthRequestOptions.UseContext(actor.ContextId, actor.AccountId);
        return await call(GetTwitchClient(actor), actor.AccountId).ConfigureAwait(false);
    }

    private ITwitchHelixClient GetTwitchClient(ChatSenderAccount actor) =>
        actor.Role == PlatformAuthRole.Broadcaster ? twitchBroadcaster : twitchBot;

    public YouTubePollTarget? GetYouTubePollTarget()
    {
        return youtubeBroadcast.CurrentBroadcast is { LiveChatId.Length: > 0 } broadcast
            && catalog.GetActiveChannel(StreamingPlatform.YouTube) is { } channel && channel.ChannelId == broadcast.ChannelId
            && FindOwner(channel.Key, actor => CanModerateYouTube(channel.Key, broadcast.LiveChatId, actor)) is not null
            ? new(channel.Key, channel.DisplayName.Length > 0 ? channel.DisplayName : channel.ChannelId, broadcast.LiveChatId)
            : null;
    }

    public Task<ChatModerationOutcome> CreateYouTubePollAsync(YouTubePollTarget target, string question, IReadOnlyList<string> options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question) || options.Count is < 2 or > 4 || options.Any(string.IsNullOrWhiteSpace))
        {
            return Task.FromResult(ChatModerationOutcome.Unavailable);
        }

        var choices = options.ToArray();
        var identity = JsonSerializer.Serialize(choices.Prepend(question).ToArray());
        return ApplyYouTubePollAsync(target, identity, () => new(HttpMethod.Post, "youtube/v3/liveChat/messages?part=snippet")
        {
            Content = JsonContent.Create(new
            {
                snippet = new
                {
                    liveChatId = target.LiveChatId,
                    type = "pollEvent",
                    pollDetails = new { metadata = new { questionText = question, options = choices.Select(option => new { optionText = option }) } },
                },
            }),
        }, "создать опрос", closed: false, ct);
    }

    public Task<ChatModerationOutcome> CloseYouTubePollAsync(YouTubePollTarget target, string pollId, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(pollId) ? Task.FromResult(ChatModerationOutcome.Unavailable)
            : ApplyYouTubePollAsync(target, pollId, () => new(HttpMethod.Post,
                $"youtube/v3/liveChat/messages/transition?id={Uri.EscapeDataString(pollId)}&status=closed&part=snippet"), "завершить опрос", closed: true, ct);

    private async Task<ChatModerationOutcome> ApplyYouTubePollAsync(YouTubePollTarget target, string identity, Func<HttpRequestMessage> createRequest,
        string action, bool closed, CancellationToken ct)
    {
        if (target.Channel.Platform != StreamingPlatform.YouTube
            || FindOwner(target.Channel, actor => CanModerateYouTube(target.Channel, target.LiveChatId, actor)) is not { } owner)
        {
            return ChatModerationOutcome.Unavailable;
        }

        using var _ = PlatformAuthRequestOptions.UseContext(owner.ContextId, owner.AccountId);
        var method = closed ? "liveChatMessages.transition" : "liveChatMessages.insert (poll)";
        return await _youtubeWrites.RunAsync(new(owner, target.LiveChatId, method, identity), closed,
            () => SendYouTubeChatRequestAsync(owner, YouTubeQuotaCosts.ChatPollWriteUnits, method, createRequest, action, ct,
                response => PublishYouTubePollResponseAsync(target, response, closed)), ct).ConfigureAwait(false);
    }

    private async Task PublishYouTubePollResponseAsync(YouTubePollTarget target, HttpResponseMessage response, bool closed)
    {
        YouTubeLiveChatItem? item;
        try
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            item = YouTubeRestLiveChatPollingClient.MapPollResponse(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning(ex, "YouTube подтвердил действие, сведения об опросе не получены");
            return;
        }

        if (item?.Poll is not { } poll || GetYouTubePollTarget() is not { } current
            || current.Channel != target.Channel || current.LiveChatId != target.LiveChatId)
        {
            return;
        }

        var mapper = new YouTubeChatMessageMapper();
        var mapped = mapper.Map(item with { Poll = poll with { IsClosed = closed } },
            target.Label, null, target.Channel.ChannelId, target.LiveChatId);
        if (mapped.Message is { } message)
        {
            var timestamp = closed ? time.GetUtcNow() : item.PublishedAtUtc ?? time.GetUtcNow();
            await events.PublishAsync(new RawChatMessageReceived(message, timestamp), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private Task<ChatModerationOutcome> ApplyYouTubeAsync(
        ChatModerationTarget target, ChatModerationRequestKind kind, ChatSenderAccount actor, CancellationToken ct)
    {
        var delete = kind == ChatModerationRequestKind.Delete;
        var cost = delete ? YouTubeQuotaCosts.ChatDeleteUnits : YouTubeQuotaCosts.ChatBanUnits;
        return SendYouTubeChatRequestAsync(actor, cost, delete ? "liveChatMessages.delete" : "liveChatBans.insert", () => delete
            ? new(HttpMethod.Delete, $"youtube/v3/liveChat/messages?id={Uri.EscapeDataString(target.MessageId)}")
            : CreateYouTubeBan(target, kind), kind.ToString(), ct);
    }

    private async Task<ChatModerationOutcome> SendYouTubeChatRequestAsync(ChatSenderAccount actor, int cost, string method,
        Func<HttpRequestMessage> createRequest, string action, CancellationToken ct,
        Func<HttpResponseMessage, Task>? onSuccess = null)
    {
        if (!quota.TryReserve(actor.Role, YouTubeQuotaPriority.CommandReply, cost, out var lease, YouTubeQuotaCategory.ChatSend))
        {
            return ChatModerationOutcome.QuotaExhausted;
        }

        using (lease)
        using (var client = clients.CreateClient(actor.Role == PlatformAuthRole.Broadcaster
                   ? YouTubeEndpoints.BroadcasterApiHttpClient : YouTubeEndpoints.BotApiHttpClient))
        using (var request = createRequest())
        {
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (YouTubeApiException ex) when (ex.Kind == YouTubeApiErrorKind.Unauthorized)
            {
                logger.LogWarning(ex, "Операция чата YouTube {Action} отменена до отправки из-за смены или отсутствия авторизации", action);
                return ChatModerationOutcome.Denied;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                lease.Commit(method);
                throw;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    lease.Commit(method);
                    if (onSuccess is not null)
                    {
                        await onSuccess(response).ConfigureAwait(false);
                    }

                    return ChatModerationOutcome.Confirmed;
                }

                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var error = YouTubeErrorClassifier.FromHttpResponse(response.StatusCode, body, action);
                lease.Commit(method, error.Kind);
                if (error.Kind == YouTubeApiErrorKind.QuotaExceeded)
                {
                    lease.MarkExhaustedFromServer();
                    return ChatModerationOutcome.QuotaExhausted;
                }

                logger.LogWarning("Операция чата YouTube {Action} отклонена, HTTP {Status}", action, (int)response.StatusCode);
                return ChatModerationOutcome.Denied;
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

namespace PoproshaykaBot.Core.Twitch.Helix;

public interface ITwitchHelixClient
{
    Task<UserInfo?> GetUserByLoginAsync(string login, CancellationToken cancellationToken = default);

    Task<UserInfo?> GetAuthenticatedUserAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserInfo>> GetUsersByIdsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default);

    Task<HelixStreamInfo?> GetStreamAsync(string broadcasterId, CancellationToken cancellationToken = default);

    Task<string?> GetArchiveVideoIdAsync(string broadcasterId, string streamId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<string?>(null);
    }

    Task<IReadOnlyList<HelixStreamInfo>> GetStreamsAsync(
        IEnumerable<string> broadcasterIds,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<HelixStreamInfo>>([]);
    }

    Task<ChannelInfo?> GetChannelInfoAsync(string broadcasterId, CancellationToken cancellationToken = default);

    Task PatchChannelAsync(string broadcasterId, PatchChannelRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameInfo>> SearchCategoriesAsync(string query, int first, CancellationToken cancellationToken = default);

    Task<GameInfo?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameInfo>> GetGamesByNamesAsync(IEnumerable<string> names, CancellationToken cancellationToken = default);

    Task<string?> SendChatMessageAsync(
        string broadcasterId,
        string senderId,
        string message,
        string? replyParentMessageId = null,
        CancellationToken cancellationToken = default);

    Task SendWhisperAsync(string fromUserId, string toUserId, string message, CancellationToken cancellationToken = default);

    Task DeleteChatMessageAsync(string broadcasterId, string moderatorId, string messageId, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException());

    Task SetChatPinAsync(string broadcasterId, string moderatorId, string messageId, bool pin, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException());

    Task<HelixChatSettings?> GetChatSettingsAsync(string broadcasterId, CancellationToken cancellationToken) =>
        Task.FromResult<HelixChatSettings?>(null);

    Task<HelixChatSettings?> UpdateChatModeAsync(string broadcasterId, string moderatorId, HelixChatMode mode, bool enabled,
        CancellationToken cancellationToken) => Task.FromResult<HelixChatSettings?>(null);

    Task<HelixAutoModSettings?> GetAutoModSettingsAsync(string broadcasterId, string moderatorId,
        CancellationToken cancellationToken) => Task.FromResult<HelixAutoModSettings?>(null);

    Task<HelixPredictionSummary?> GetLatestPredictionAsync(string broadcasterId, CancellationToken cancellationToken) =>
        Task.FromResult<HelixPredictionSummary?>(null);

    Task BanChatUserAsync(string broadcasterId, string moderatorId, string userId, int? durationSeconds, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException());

    Task<IReadOnlyDictionary<string, GlobalBadgeInfo>> GetGlobalChatBadgesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, GlobalBadgeInfo>> GetChannelChatBadgesAsync(string broadcasterId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyDictionary<string, GlobalBadgeInfo>>(new Dictionary<string, GlobalBadgeInfo>(StringComparer.Ordinal));
    }

    Task<IReadOnlyDictionary<string, GlobalEmoteInfo>> GetGlobalChatEmotesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, GlobalEmoteInfo>> GetChannelChatEmotesAsync(string broadcasterId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyDictionary<string, GlobalEmoteInfo>>(new Dictionary<string, GlobalEmoteInfo>(StringComparer.Ordinal));
    }

    Task<string> CreateEventSubSubscriptionAsync(
        string type,
        string version,
        IReadOnlyDictionary<string, string> condition,
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteEventSubSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EventSubSubscriptionInfo>> GetEventSubSubscriptionsByUserAsync(string userId, CancellationToken cancellationToken = default);

    Task<HelixPollInfo> CreatePollAsync(CreatePollRequest request, CancellationToken cancellationToken = default);

    Task<HelixPollInfo> EndPollAsync(EndPollRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HelixPollInfo>> GetPollsAsync(
        string broadcasterId,
        int first = 20,
        CancellationToken cancellationToken = default);
}

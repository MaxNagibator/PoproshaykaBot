namespace PoproshaykaBot.Core.Diagnostics;

public enum YouTubeChatTransport
{
    None = 0,
    GrpcStream = 1,
    RestPolling = 2,
    InnerTube = 3,
    HttpStream = 4,
}

public sealed record YouTubeChatStatus(
    ConnectionState State,
    YouTubeChatTransport Transport,
    ChatReadIssue Issue,
    string? Channel,
    string? LiveChatId,
    DateTimeOffset? ConnectedSince,
    DateTimeOffset? LastBatchAt,
    DateTimeOffset? LastMessageAt,
    long ReceivedMessages,
    int GapCount,
    int ReconnectAttempt,
    TimeSpan? PollingInterval = null,
    DateTimeOffset? LastGapStartedAt = null,
    DateTimeOffset? LastSubscriptionRestoredAt = null,
    IReadOnlyDictionary<YouTubeChatTransport, TimeSpan>? TransportTime = null,
    IReadOnlyDictionary<string, int>? TransportReasons = null,
    DateTimeOffset? LastTransportChangeUtc = null,
    int IdleGrpcDelays = 0,
    int IdleRestDelays = 0,
    int EndedChatSignals = 0,
    int EndedChatRefreshes = 0,
    int IdleHttpStreamDelays = 0)
{
    public ChatConnectionStatus ToChatConnectionStatus() =>
        new(State, Channel, ConnectedSince, LastMessageAt, Issue, LastGapStartedAt, LastSubscriptionRestoredAt);
}

public interface IYouTubeChatDiagnostics
{
    YouTubeChatStatus CaptureDiagnostics();
}

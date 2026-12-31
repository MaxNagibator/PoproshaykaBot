namespace PoproshaykaBot.Core.Diagnostics;

public sealed record ObsConnectionStatus(
    ConnectionState State,
    DateTimeOffset? LastEventAt,
    bool? IsEnabled = null,
    string? ObsWebSocketVersion = null,
    string? ErrorMessage = null,
    ObsConnectionAttempts? Attempts = null);

public sealed record ObsConnectionAttempts(
    DateTimeOffset? LastConnectedAt,
    ObsConnectionFailure Failure,
    int RetryCount);

public enum ObsConnectionFailure
{
    None = 0,
    Interrupted = 1,
    Network = 2,
    WebSocket = 3,
    Other = 4,
}

using System.Net;

namespace PoproshaykaBot.Core.YouTube.Client;

public sealed class YouTubeApiException(
    YouTubeApiErrorKind kind,
    string message,
    string? reason = null,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public YouTubeApiErrorKind Kind { get; } = kind;

    public string? Reason { get; } = reason;

    public HttpStatusCode? StatusCode { get; } = statusCode;

    internal System.Net.Http.Headers.RetryConditionHeaderValue? RetryAfter { get; init; }

    internal TimeSpan RetryDelay(DateTimeOffset now)
    {
        if (RetryAfter is null || Kind is not (YouTubeApiErrorKind.RateLimitExceeded or YouTubeApiErrorKind.Transient))
        {
            return TimeSpan.Zero;
        }

        var requested = RetryAfter.Delta ?? RetryAfter.Date - now;
        return requested > TimeSpan.Zero ? requested.Value : TimeSpan.Zero;
    }

    internal bool QuotaExhaustionRecorded { get; init; }
}

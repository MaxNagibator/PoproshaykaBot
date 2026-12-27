using PoproshaykaBot.Core.YouTube.Quota;

namespace PoproshaykaBot.Core.Diagnostics;

public sealed record YouTubeQuotaStatus(
    string? ProjectKey,
    DateOnly PacificDate,
    DateTimeOffset NextResetAt,
    int DailyBudget,
    int CommittedUnits,
    int ReservedUnits,
    int BotCommittedUnits,
    int BroadcasterCommittedUnits,
    int Tier1RemainingUnits,
    bool ExhaustedByServer,
    YouTubeQuotaReliability Reliability,
    bool CanWriteFile,
    IReadOnlyDictionary<YouTubeQuotaCategory, int>? CategoryUnits = null,
    DateTimeOffset? LastChangeUtc = null,
    YouTubeQuotaDay? PreviousDay = null,
    IReadOnlyDictionary<string, YouTubeMethodUsage>? Methods = null,
    int DuplicateWrites = 0,
    int SendRetryAfterResponses = 0,
    int SendsExpiringBeforeRetry = 0);

public sealed record YouTubeMethodUsage(int Calls, int Units, int MinimumCostCalls = 0);

public sealed record YouTubeQuotaDay(
    DateOnly PacificDate,
    int DailyBudget,
    int CommittedUnits,
    int BotCommittedUnits,
    int BroadcasterCommittedUnits,
    bool ExhaustedByServer,
    DateTimeOffset? LastChangeUtc,
    IReadOnlyDictionary<YouTubeQuotaCategory, int> CategoryUnits,
    IReadOnlyDictionary<string, YouTubeMethodUsage>? Methods = null);

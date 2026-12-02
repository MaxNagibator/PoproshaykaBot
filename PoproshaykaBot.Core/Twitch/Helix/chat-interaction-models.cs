using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Twitch.Helix;

public enum HelixChatMode
{
    None = 0,
    EmoteOnly = 1,
    FollowersOnly = 2,
    SubscribersOnly = 3,
    Slow = 4,
    Unique = 5,
}

public sealed record HelixChatSettings(
    [property: JsonPropertyName("emote_mode")] bool EmoteOnly,
    [property: JsonPropertyName("follower_mode")] bool FollowersOnly,
    [property: JsonPropertyName("follower_mode_duration")] int? FollowerMinutes,
    [property: JsonPropertyName("subscriber_mode")] bool SubscribersOnly,
    [property: JsonPropertyName("slow_mode")] bool Slow,
    [property: JsonPropertyName("slow_mode_wait_time")] int? SlowSeconds,
    [property: JsonPropertyName("unique_chat_mode")] bool Unique);

public sealed record HelixAutoModSettings(
    [property: JsonPropertyName("overall_level")] int? OverallLevel,
    int Disability,
    int Aggression,
    [property: JsonPropertyName("sexuality_sex_or_gender")] int SexualitySexOrGender,
    int Misogyny,
    int Bullying,
    int Swearing,
    [property: JsonPropertyName("race_ethnicity_or_religion")] int RaceEthnicityOrReligion,
    [property: JsonPropertyName("sex_based_terms")] int SexBasedTerms);

public sealed record HelixPredictionSummary(string Id, string Title, string Status, IReadOnlyList<HelixPredictionOutcome> Outcomes);

public sealed record HelixPredictionOutcome(string Id, string Title, int? Users);

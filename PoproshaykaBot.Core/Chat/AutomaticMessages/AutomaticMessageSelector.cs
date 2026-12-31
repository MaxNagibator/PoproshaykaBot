namespace PoproshaykaBot.Core.Chat.AutomaticMessages;

public static class AutomaticMessageSelector
{
    public static IEnumerable<AutomaticMessageRule> Select(
        IEnumerable<AutomaticMessageRule> rules,
        AutomaticMessageFact fact)
    {
        var selectedBlocks = new HashSet<Guid>();

        foreach (var rule in rules)
        {
            if (!MatchesTrigger(rule, fact))
            {
                continue;
            }

            var matches = rule.Otherwise ? rule.AlternativeBlockId is not null : MatchesConditions(rule.Conditions, fact);

            if (matches && (rule.AlternativeBlockId is not { } block || selectedBlocks.Add(block)))
            {
                yield return rule;
            }
        }
    }

    internal static bool MatchesTrigger(AutomaticMessageRule rule, AutomaticMessageFact fact)
    {
        if (!rule.Enabled || rule.Trigger != fact.Trigger)
            return false;

        return rule.Trigger switch
        {
            AutomaticMessageTrigger.ObsOutputStopped => string.Equals(
                rule.ObsOutputName, fact.ObsOutputName, StringComparison.OrdinalIgnoreCase),
            AutomaticMessageTrigger.Timer => rule.Id == fact.TimerRuleId,
            _ => true,
        };
    }

    private static bool MatchesConditions(AutomaticMessageConditions conditions, AutomaticMessageFact fact)
    {
        return (!conditions.RequirePrimaryTwitchOutput || fact.PrimaryTwitchOutputActive == true)
            && (!conditions.RequireActiveSourceChannel || fact.SourceChannelActive == true)
            && (conditions.Profiles.Length == 0
                || fact.ProfileId is { } profile && conditions.Profiles.Contains(profile))
            && (conditions.SourcePlatforms.Length == 0
                || fact.SourceChannel is { } source && conditions.SourcePlatforms.Contains(source.Platform))
            && (conditions.SourceChannels.Length == 0
                || fact.SourceChannel is { } channel && conditions.SourceChannels.Contains(channel));
    }
}

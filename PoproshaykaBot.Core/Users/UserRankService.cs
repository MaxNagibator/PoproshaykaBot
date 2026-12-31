using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Settings;

namespace PoproshaykaBot.Core.Users;

public sealed class UserRankService(SettingsManager settingsManager)
{
    public PointTerm PointTerm => settingsManager.Current.Ranks.PointTerm;

    public UserRank GetRank(long messageCount) => GetRank(messageCount, settingsManager.Current.Ranks.Ranks);

    public static UserRank GetRank(long messageCount, IReadOnlyList<UserRank> ranks)
    {
        if (messageCount < 0)
        {
            return new("⛓️", "КАТОРЖНИК", 0);
        }

        ArgumentNullException.ThrowIfNull(ranks);
        UserRank? match = null;
        for (var index = 0; index < ranks.Count; index++)
        {
            var rank = ranks[index];
            if (rank.MinMessages <= (ulong)messageCount && (match is null || rank.MinMessages > match.MinMessages))
            {
                match = rank;
            }
        }

        return match ?? (ranks.Count > 0 ? UserRank.Unranked : new("♟", "ПЕШКА", 0, 3));
    }

    public string GetRankDisplay(long messageCount) => GetRankDisplay(GetRank(messageCount));

    public static string GetRankDisplay(UserRank rank)
    {
        ArgumentNullException.ThrowIfNull(rank);
        return $"{rank.Emoji} {rank.DisplayName}";
    }

    public string FormatPoints(long count)
    {
        return $"{FormattingUtils.FormatNumber(count)} {PointTerm.ForCount(count)}";
    }
}

using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Users;

namespace PoproshaykaBot.Wpf.ViewModels;

internal sealed class UserStatisticsRowFactory(RanksSettings settings, ChannelsSettings? channels)
{
    private readonly UserRank[] _ranks = [.. settings.Ranks];
    private readonly PointTerm _term = new()
    {
        Singular = settings.PointTerm.Singular,
        Few = settings.PointTerm.Few,
        Many = settings.PointTerm.Many,
    };

    public bool Matches(RanksSettings current, ChannelsSettings? catalog)
    {
        return _term.Singular == current.PointTerm.Singular
            && _term.Few == current.PointTerm.Few
            && _term.Many == current.PointTerm.Many
            && _ranks.SequenceEqual(current.Ranks)
            && (channels?.Channels ?? []).Select(static c => (c.Platform, c.ChannelId, c.DisplayName))
                .SequenceEqual((catalog?.Channels ?? []).Select(static c => (c.Platform, c.ChannelId, c.DisplayName)));
    }

    public UserStatisticsRowViewModel Create(ViewerAggregateStatistics aggregate, UserAvatarViewModel avatar)
    {
        var rank = UserRankService.GetRank(aggregate.Points, _ranks);
        var standing = UserRankStanding.Create(aggregate.Points, UserRankService.GetRankDisplay(rank), rank, _ranks);

        return new(aggregate, standing, _term, channels, legacySource: null)
        {
            Avatar = avatar,
        };
    }
}

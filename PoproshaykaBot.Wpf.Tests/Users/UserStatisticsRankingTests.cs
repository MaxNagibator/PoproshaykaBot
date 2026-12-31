using KeepShell.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Users;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using System.IO;

namespace PoproshaykaBot.Wpf.Tests.Users;

[TestFixture]
public class UserStatisticsRankingTests
{
    private static readonly PointTerm Term = new();

    private static readonly List<UserRank> Ranks =
    [
        new("♟", "ПЕШКА", 0),
        new("♞", "КОНЬ", 300),
        new("♜", "ЛАДЬЯ", 1000),
    ];

    private static UserStatisticsRowViewModel Row(string name, ulong messages, ulong bonus = 0, ulong penalty = 0)
    {
        var source = new UserStatistics
        {
            UserId = name + "-id",
            Name = name,
            MessageCount = messages,
            BonusPoints = bonus,
            PenaltyPoints = penalty,
        };

        var current = Ranks
            .Where(rank => source.Points >= (long)rank.MinMessages)
            .OrderByDescending(rank => rank.MinMessages)
            .FirstOrDefault() ?? Ranks[0];

        var standing = UserRankStanding.Create(source.Points, $"{current.Emoji} {current.DisplayName}", current, Ranks);

        return new(source, standing, Term);
    }

    private static List<UserStatisticsRowViewModel> Sample()
    {
        return
        [
            Row("borland", 100),
            Row("Anna", 300, bonus: 200),
            Row("zed", 50, penalty: 500),
        ];
    }

    [TestCase(UserStatisticsSortKey.Points, true, "Anna,borland,zed")]
    [TestCase(UserStatisticsSortKey.Points, false, "zed,borland,Anna")]
    [TestCase(UserStatisticsSortKey.Messages, true, "Anna,borland,zed")]
    [TestCase(UserStatisticsSortKey.Messages, false, "zed,borland,Anna")]
    [TestCase(UserStatisticsSortKey.Name, false, "Anna,borland,zed")]
    [TestCase(UserStatisticsSortKey.Name, true, "zed,borland,Anna")]
    [TestCase(UserStatisticsSortKey.Rank, true, "Anna,borland,zed")]
    [TestCase(UserStatisticsSortKey.Rank, false, "zed,borland,Anna")]
    public void Orders_rows_by_key_and_direction(UserStatisticsSortKey sortKey, bool descending, string expected)
    {
        var ordered = UserStatisticsRanking.Arrange(Sample(), sortKey, descending);

        Assert.That(string.Join(',', ordered.Select(row => row.Name)), Is.EqualTo(expected));
    }

    [Test]
    public void Numbers_positions_from_one_in_display_order()
    {
        var ordered = UserStatisticsRanking.Arrange(Sample(), UserStatisticsSortKey.Name, false);

        Assert.That(ordered.Select(row => row.Position), Is.EqualTo(new[] { 1, 2, 3 }));
    }

    [Test]
    public void Shares_are_measured_against_the_richest_row_of_the_set()
    {
        var ordered = UserStatisticsRanking.Arrange(Sample(), UserStatisticsSortKey.Name, false);

        Assert.Multiple(() =>
        {
            Assert.That(ordered[0].Share, Is.EqualTo(1).Within(0.0001));
            Assert.That(ordered[1].Share, Is.EqualTo(0.2).Within(0.0001));
            Assert.That(ordered[2].Share, Is.EqualTo(UserStatisticsRanking.MinimumShare));
        });
    }

    [Test]
    public void Recounts_positions_and_shares_after_filtering()
    {
        var filtered = Sample().Where(row => row.Name != "Anna").ToList();

        var ordered = UserStatisticsRanking.Arrange(filtered, UserStatisticsSortKey.Points, true);

        Assert.Multiple(() =>
        {
            Assert.That(ordered.Select(row => row.Name), Is.EqualTo(new[] { "borland", "zed" }));
            Assert.That(ordered.Select(row => row.Position), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(ordered[0].Share, Is.EqualTo(1).Within(0.0001));
        });
    }

    [Test]
    public void Keeps_the_bar_visible_when_nobody_has_points()
    {
        var ordered = UserStatisticsRanking.Arrange([Row("empty", 0)], UserStatisticsSortKey.Points, true);

        Assert.That(ordered[0].Share, Is.EqualTo(UserStatisticsRanking.MinimumShare));
    }

    [Test]
    public void Breaks_equal_ranks_by_points_and_then_by_name()
    {
        var rows = new List<UserStatisticsRowViewModel>
        {
            Row("bob", 10),
            Row("alice", 250),
            Row("carol", 250),
        };

        var ordered = UserStatisticsRanking.Arrange(rows, UserStatisticsSortKey.Rank, true);

        Assert.That(ordered.Select(row => row.Name), Is.EqualTo(new[] { "alice", "carol", "bob" }));
    }

    private static UserStatisticsRowViewModel LadderRow(IReadOnlyList<UserRank> ranks, ulong messages, ulong penalty = 0)
    {
        var source = new UserStatistics
        {
            UserId = "ladder-id",
            Name = "ladder",
            MessageCount = messages,
            PenaltyPoints = penalty,
        };

        var points = source.Points;

        var current = points < 0
            ? new("⛓️", "КАТОРЖНИК", 0)
            : ranks.Where(rank => points >= (long)rank.MinMessages).OrderByDescending(rank => rank.MinMessages).FirstOrDefault()
              ?? UserRank.Unranked;

        var standing = UserRankStanding.Create(points, $"{current.Emoji} {current.DisplayName}", current, ranks);

        return new(source, standing, Term);
    }

    private static string Shape(IEnumerable<UserRankLadderStep> steps)
    {
        return string.Join(' ', steps.Select(step => step.IsGap
            ? $"[{step.HiddenCount}]"
            : step.IsCurrent ? $">{step.Name}" : step.IsReached ? $"+{step.Name}" : step.Name));
    }

    [Test]
    public void Ladder_lists_every_rank_from_the_top_and_marks_the_way_up()
    {
        var ladder = LadderRow(Ranks, 400).RankLadder!;
        var steps = ladder.Arrange(false);

        Assert.Multiple(() =>
        {
            Assert.That(Shape(steps), Is.EqualTo("ЛАДЬЯ >КОНЬ +ПЕШКА"));
            Assert.That(steps.Select(step => step.ThresholdText.Replace(' ', ' ')), Is.EqualTo(new[] { "1 000", "300", "0" }));
            Assert.That(ladder.Current.HasProgress, Is.True);
            Assert.That(ladder.Current.ProgressText.Replace(' ', ' '), Is.EqualTo("ещё 600 баллов · 400 из 1 000"));
            Assert.That(ladder.Current.ProgressTrack.Value, Is.EqualTo(100d / 700).Within(0.0001));
            Assert.That(ladder.Summary, Is.EqualTo("Путь по рангам: ранг КОНЬ, до ранга ЛАДЬЯ ещё 600 баллов"));
            Assert.That(steps.Select(step => step.IsAboveReached), Is.EqualTo(new[] { false, false, true }));
            Assert.That(steps[0].HasAbove, Is.False);
            Assert.That(steps[^1].HasBelow, Is.False);
        });
    }

    [Test]
    public void Ladder_counts_a_step_reached_on_its_exact_threshold()
    {
        var ladder = LadderRow(Ranks, 300).RankLadder!;

        Assert.Multiple(() =>
        {
            Assert.That(Shape(ladder.Arrange(false)), Is.EqualTo("ЛАДЬЯ >КОНЬ +ПЕШКА"));
            Assert.That(ladder.Current.ProgressText.Replace(' ', ' '), Is.EqualTo("ещё 700 баллов · 300 из 1 000"));
            Assert.That(ladder.Current.ProgressTrack.Value, Is.Zero);
        });
    }

    [Test]
    public void Ladder_says_the_top_rank_has_nowhere_left_to_grow()
    {
        var ladder = LadderRow(Ranks, 1000).RankLadder!;

        Assert.Multiple(() =>
        {
            Assert.That(Shape(ladder.Arrange(false)), Is.EqualTo(">ЛАДЬЯ +КОНЬ +ПЕШКА"));
            Assert.That(ladder.Current.HasProgress, Is.False);
            Assert.That(ladder.Current.ProgressText.Replace(' ', ' '), Is.EqualTo("Максимальный ранг"));
            Assert.That(ladder.Summary, Is.EqualTo("Путь по рангам: ранг ЛАДЬЯ, это максимальный ранг"));
        });
    }

    [Test]
    public void Ladder_puts_a_negative_balance_below_every_step()
    {
        var ladder = LadderRow(Ranks, 10, penalty: 60).RankLadder!;

        Assert.Multiple(() =>
        {
            Assert.That(Shape(ladder.Arrange(false)), Is.EqualTo("ЛАДЬЯ КОНЬ ПЕШКА >КАТОРЖНИК"));
            Assert.That(ladder.Current.ThresholdText, Is.Empty);
            Assert.That(ladder.Current.ProgressText.Replace(' ', ' '), Is.EqualTo($"ещё 50 баллов · {UiCulture.Russian.NumberFormat.NegativeSign}50 из 0"));
            Assert.That(ladder.Current.ProgressTrack.Value, Is.Zero);
            Assert.That(ladder.Summary, Is.EqualTo("Путь по рангам: ранг КАТОРЖНИК, до ранга ПЕШКА ещё 50 баллов"));
        });
    }

    [Test]
    public void Ladder_shows_an_unranked_user_under_the_lowest_step_of_a_hand_edited_list()
    {
        var row = LadderRow([new("♟", "ПЕШКА", 500)], 10);
        var ladder = row.RankLadder!;

        Assert.Multiple(() =>
        {
            Assert.That(row.RankDisplay, Is.EqualTo("🌱 БЕЗ РАНГА"));
            Assert.That(row.RankOrder, Is.Zero);
            Assert.That(Shape(ladder.Arrange(false)), Is.EqualTo("ПЕШКА >БЕЗ РАНГА"));
            Assert.That(ladder.Current.ProgressText.Replace(' ', ' '), Is.EqualTo("ещё 490 баллов · 10 из 500"));
            Assert.That(ladder.Current.ProgressTrack.Value, Is.EqualTo(10d / 500).Within(0.0001));
        });
    }

    [Test]
    public void Ladder_is_absent_when_the_list_of_ranks_is_empty()
    {
        Assert.That(LadderRow([], 10).HasRankLadder, Is.False);
    }

    private static readonly List<UserRank> LongRanks =
    [
        .. Enumerable.Range(0, 16).Select(index => new UserRank("♟", $"R{index:00}", (ulong)(index * 100))),
    ];

    [TestCase(0UL, "R15 [12] R02 R01 >R00")]
    [TestCase(750UL, "R15 [5] R09 R08 >R07 +R06 +R05 [4] +R00")]
    [TestCase(1100UL, "R15 R14 R13 R12 >R11 +R10 +R09 [8] +R00")]
    [TestCase(1400UL, "R15 >R14 +R13 +R12 [11] +R00")]
    [TestCase(1500UL, ">R15 +R14 +R13 [12] +R00")]
    public void Long_ladder_folds_distant_steps_around_the_current_one(ulong messages, string expected)
    {
        var ladder = LadderRow(LongRanks, messages).RankLadder!;

        Assert.Multiple(() =>
        {
            Assert.That(Shape(ladder.Arrange(false)), Is.EqualTo(expected));
            Assert.That(ladder.Arrange(true), Has.Count.EqualTo(16));
            Assert.That(ladder.CanCollapse, Is.True);
        });
    }

    [Test]
    public void Ladder_that_folds_nothing_offers_no_expand_link()
    {
        var ladder = LadderRow([.. LongRanks.Take(9)], 400).RankLadder!;

        Assert.Multiple(() =>
        {
            Assert.That(ladder.CanCollapse, Is.False);
            Assert.That(ladder.Arrange(false), Has.Count.EqualTo(9));
        });
    }

    [Test]
    public void Shows_a_plain_zero_instead_of_a_signed_one()
    {
        var row = Row("quiet", 10);

        Assert.Multiple(() =>
        {
            Assert.That(row.BonusDisplay, Is.EqualTo("0"));
            Assert.That(row.PenaltyDisplay, Is.EqualTo("0"));
            Assert.That(row.HasBonus, Is.False);
            Assert.That(row.HasPenalty, Is.False);
        });
    }

    [TestCase(1, 421, "1-е место из 421")]
    [TestCase(12, 12, "12-е место из 12")]
    [TestCase(0, 421, "")]
    [TestCase(3, 0, "")]
    public void Names_the_place_out_of_the_set(int position, int total, string expected)
    {
        Assert.That(UserStatisticsRanking.DescribePlace(position, total), Is.EqualTo(expected));
    }

    [TestCase(UserStatisticsSortKey.None, "", "d", "4-е место из 5")]
    [TestCase(UserStatisticsSortKey.Name, "", "d", "4-е место из 5")]
    [TestCase(UserStatisticsSortKey.Messages, "", "a", "1-е место из 5")]
    [TestCase(UserStatisticsSortKey.None, "dim", "d", "4-е место из 5")]
    [TestCase(UserStatisticsSortKey.Name, "egor", "e", "5-е место из 5")]
    [TestCase(UserStatisticsSortKey.None, "", "b", "2-е место из 5")]
    [TestCase(UserStatisticsSortKey.Name, "clara", "c", "2-е место из 5")]
    public void Inspector_place_is_by_points_over_the_whole_set(UserStatisticsSortKey sortBy, string filter, string userId, string expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "poproshayka-place-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var page = CreatePage(directory,
            [
                new() { UserId = "a", Name = "anna", MessageCount = 10, BonusPoints = 490 },
                new() { UserId = "b", Name = "boris", MessageCount = 300 },
                new() { UserId = "c", Name = "clara", MessageCount = 300 },
                new() { UserId = "d", Name = "dima", MessageCount = 100 },
                new() { UserId = "e", Name = "egor", MessageCount = 50 },
            ]);

            page.SortByCommand.Execute(sortBy);
            page.FilterText = filter;

            Assert.That(page.TrySelect(userId), Is.True);
            Assert.That(page.SelectedPlaceText, Is.EqualTo(expected));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(5UL, 1_000UL, 0UL, true, false)]
    [TestCase(97UL, 3UL, 0UL, false, false)]
    [TestCase(100UL, 0UL, 0UL, false, false)]
    [TestCase(0UL, 0UL, 0UL, false, false)]
    [TestCase(0UL, 0UL, 50UL, false, false)]
    [TestCase(1_000UL, 20UL, 990UL, false, true)]
    public void Marks_a_composition_part_too_small_to_see_on_the_bar(
        ulong messages, ulong bonus, ulong penalty, bool messagesTiny, bool bonusTiny)
    {
        var row = Row("mix", messages, bonus, penalty);

        Assert.Multiple(() =>
        {
            Assert.That(row.IsMessagesTrackTiny, Is.EqualTo(messagesTiny));
            Assert.That(row.IsBonusTrackTiny, Is.EqualTo(bonusTiny));
            Assert.That(row.HasTinyTrack, Is.EqualTo(messagesTiny || bonusTiny));
            Assert.That(row.MessagesTrack.Value, Is.EqualTo(messages), "Сегменты делят заработанное без штрафа");
            Assert.That(row.BonusTrack.Value, Is.EqualTo(bonus), "Сегменты делят заработанное без штрафа");
        });
    }

    [TestCase(375UL, 2_900UL, 10UL, 3_265d, 10d, false)]
    [TestCase(100UL, 0UL, 0UL, 100d, 0d, false)]
    [TestCase(100UL, 20UL, 120UL, 0d, 1d, true)]
    [TestCase(100UL, 20UL, 500UL, 0d, 1d, true)]
    [TestCase(0UL, 0UL, 50UL, 0d, 1d, true)]
    [TestCase(0UL, 0UL, 0UL, 0d, 0d, false)]
    [TestCase(9_007_199_254_740_993UL, 0UL, 9_007_199_254_740_992UL, 1d, 9_007_199_254_740_992d, false)]
    public void Cuts_the_penalty_out_of_the_earned_bar(
        ulong messages, ulong bonus, ulong penalty, double net, double cut, bool cutWhole)
    {
        var row = Row("cut", messages, bonus, penalty);

        Assert.Multiple(() =>
        {
            Assert.That(row.EarnedNetTrack.Value, Is.EqualTo(net));
            Assert.That(row.PenaltyCutTrack.Value, Is.EqualTo(cut));
            Assert.That(row.IsPenaltyCutWhole, Is.EqualTo(cutWhole));
            Assert.That(row.HasPenalty, Is.EqualTo(penalty > 0), "Засечка и вырез видны при любом ненулевом штрафе");
        });
    }

    [Test]
    public void Equal_totals_do_not_hide_changes_inside_the_account_or_channel_list()
    {
        var row = Row("Alex", 6);
        var data = row.Aggregate;
        var account = data.Accounts.Single();
        var counter = data.ChannelBreakdowns.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.TryRefreshChannels(data with { Accounts = [account with { }], ChannelBreakdowns = [counter with { }] }), Is.True);
            Assert.That(row.Aggregate, Is.SameAs(data));
            Assert.That(row.TryRefreshChannels(data with { Accounts = [account with { Name = "Bob" }] }), Is.False);
            Assert.That(row.Aggregate, Is.SameAs(data));

            var next = data with { ChannelBreakdowns = [counter with { BonusPoints = 2, PenaltyPoints = 2 }] };
            Assert.That(row.TryRefreshChannels(next), Is.True);
            Assert.That(row.Aggregate, Is.SameAs(next));
        }
    }

    [Test]
    public void Reused_row_keeps_activity_current_after_midnight()
    {
        var seen = DateTime.Today.AddHours(12);
        var source = new UserStatistics { UserId = "id", Name = "Alex", FirstSeen = seen, LastSeen = seen, MessageCount = 6 };
        var row = new UserStatisticsRowViewModel(source, Row("Alex", 6).Standing, Term);
        var now = new DateTimeOffset(seen);
        row.RefreshActivity(now, isSelected: false);
        var initial = row.LastSeenDisplay;
        Assert.That(row.DaysInChatDisplay, Is.EqualTo("1"));
        Assert.That(row.DailyRateDisplay, Is.EqualTo("6,0"));

        var changes = new List<string?>();
        row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        row.RefreshActivity(now.AddDays(1), isSelected: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.LastSeenDisplay, Is.Not.EqualTo(initial));
            Assert.That(row.DaysInChatDisplay, Is.EqualTo("2"));
            Assert.That(row.DailyRateDisplay, Is.EqualTo("3,0"));
            Assert.That(changes, Is.EquivalentTo(new[] { nameof(row.LastSeenDisplay), nameof(row.DaysInChatDisplay), nameof(row.DailyRateDisplay) }));
        }
    }

    [Test]
    public void Counts_what_the_filter_left_on_screen()
    {
        Assert.That(UserStatisticsRanking.DescribeVisibleCount(12, 421), Is.EqualTo("Показано 12 из 421"));
    }

    [Test]
    public void Marks_only_the_first_three_rows_as_leaders()
    {
        var rows = new List<UserStatisticsRowViewModel>
        {
            Row("a", 400),
            Row("b", 300),
            Row("c", 200),
            Row("d", 100),
        };

        var ordered = UserStatisticsRanking.Arrange(rows, UserStatisticsSortKey.Points, true);

        Assert.That(ordered.Select(row => row.IsTopThree), Is.EqualTo(new[] { true, true, true, false }));
    }

    private static UserStatisticsPageViewModel CreatePage(string directory, List<UserStatistics> users)
    {
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(directory, "settings.json"));
        var statistics = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var eventBus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);

        statistics.SeedPlatform(StreamingPlatform.Twitch, users);

        return new(
            statistics,
            null!,
            new UserRankService(settingsManager),
            new UserPointsManagementService(statistics, settingsManager, eventBus, NullLogger<UserPointsManagementService>.Instance),
            new FakeChannelProvider(),
            settingsManager,
            null!,
            eventBus,
            new MemorySettings(),
            FakeAvatarCache.CreateProvider());
    }

    private sealed class FakeChannelProvider : IChannelProvider
    {
        public string? Channel => "test";
    }
}

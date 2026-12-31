using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Users;

namespace PoproshaykaBot.Core.Tests.Users;

[TestFixture]
public sealed class UserRankServiceTests
{
    [TestCase(0, "🌱 БЕЗ РАНГА")]
    [TestCase(299, "🌱 БЕЗ РАНГА")]
    [TestCase(300, "♞ КОНЬ")]
    [TestCase(1500, "♜ ЛАДЬЯ")]
    [TestCase(-1, "⛓️ КАТОРЖНИК")]
    public void GetRankDisplay_ListWithoutZeroThreshold_NeverGivesAnUnreachedRank(long points, string expected)
    {
        var service = CreateService([new("♜", "ЛАДЬЯ", 1000), new("♞", "КОНЬ", 300)]);

        Assert.That(service.GetRankDisplay(points), Is.EqualTo(expected));
    }

    [Test]
    public void GetRank_BelowEveryThreshold_ReturnsUnranked()
    {
        var service = CreateService([new("♞", "КОНЬ", 300)]);

        Assert.That(service.GetRank(10), Is.SameAs(UserRank.Unranked));
    }

    [Test]
    public void GetRank_ListWithZeroThreshold_ReturnsLowestRankFromStart()
    {
        var service = CreateService([new("♞", "КОНЬ", 300), new("♟", "ПЕШКА", 0)]);

        Assert.That(service.GetRank(0).Name, Is.EqualTo("ПЕШКА"));
    }

    [Test]
    public void GetRank_UsesHighestReachedThresholdAndFirstRankOnATie()
    {
        var ranks = new List<UserRank>
        {
            new("A", "A", 10),
            new("B", "B", 200),
            new("C", "C", 100),
            new("D", "D", 200),
            new("E", "E", 300),
        };
        var service = CreateService(ranks);

        Assert.That(service.GetRank(250), Is.SameAs(ranks[1]));
        Assert.That(service.GetRank(100), Is.SameAs(ranks[2]));
        Assert.That(ranks.Select(rank => rank.Name), Is.EqualTo(new[] { "A", "B", "C", "D", "E" }));
    }

    [Test]
    public void GetRank_EmptyList_KeepsBuiltInPawn()
    {
        var service = CreateService([]);

        Assert.That(service.GetRankDisplay(0), Is.EqualTo("♟ ПЕШКА III"));
    }

    private static UserRankService CreateService(List<UserRank> ranks)
    {
        var settings = new AppSettings();
        settings.Ranks.Ranks = ranks;

        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        return new(settingsManager);
    }
}

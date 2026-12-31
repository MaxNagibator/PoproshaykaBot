using PoproshaykaBot.Core.Donations;
using System.Text.Json;

namespace PoproshaykaBot.Core.Tests.Donations;

[TestFixture]
public sealed class DonateStreamHistoryTests
{
    private static DonateStreamHistoryPage Page(int page, int last, int total, params string[] ids)
    {
        var rows = ids.Select(uid => new { uid, date = "2026-12-10 12:00:00", nickname = "Один ник", message = "Одинаковый текст", sum = "10.20", is_hand = true, field_private_comment = "не для журнала" });
        return DonateStreamHistoryPage.Parse(JsonSerializer.SerializeToElement(new { response = new { current_page = page, last_page = last, total, data = rows } }));
    }

    [Test]
    public void FullReadAndRestartKeepDistinctIdsAndOnlyAllowedFields()
    {
        var batch = new DonateStreamHistoryBatch();
        batch.Add("owner", Page(1, 2, 2, "id-a"));
        Assert.Throws<InvalidOperationException>(() => _ = batch.Entries);
        batch.Add("owner", Page(2, 2, 2, "id-b"));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "history.json");
        try
        {
            var entries = batch.Entries.ToArray();
            Assert.That(DonateStreamHistoryJournal.Merge(path, entries), Is.EqualTo(2));
            Assert.That(DonateStreamHistoryJournal.Merge(path, entries), Is.Zero);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var rows = json.RootElement.EnumerateArray().ToArray();
            Assert.That(rows.Select(r => r.GetProperty("Uid").GetString()), Is.EquivalentTo(new[] { "id-a", "id-b" }));
            Assert.That(rows[0].EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "Uid", "Date", "Nickname", "Message", "Amount", "IsManual" }));
            Assert.That(rows[0].GetProperty("Amount").GetDecimal(), Is.EqualTo(10.20m));
            Assert.That(rows[0].GetProperty("IsManual").GetBoolean(), Is.True);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [TestCase("other", 2, 2, 2, "b")]
    [TestCase("owner", 1, 2, 2, "b")]
    [TestCase("owner", 2, 3, 3, "b")]
    [TestCase("owner", 2, 2, 2, "a")]
    public void RejectsAccountChangePageDriftOrOverlap(string account, int number, int last, int total, string uid)
    {
        var batch = new DonateStreamHistoryBatch();
        batch.Add("owner", Page(1, 2, 2, "a"));
        Assert.Throws<InvalidDataException>(() => batch.Add(account, Page(number, last, total, uid)));
        Assert.That(batch.Complete, Is.False);
    }

    [Test]
    public void IncompleteFinalPageCannotCommit()
    {
        var batch = new DonateStreamHistoryBatch();
        Assert.Throws<InvalidDataException>(() => batch.Add("owner", Page(1, 1, 2, "a")));
        Assert.Throws<InvalidOperationException>(() => _ = batch.Entries);
    }

    [Test]
    public void EmptyHistoryCompletesWithoutInventingAnEntry()
    {
        var batch = new DonateStreamHistoryBatch();
        batch.Add("owner", Page(1, 1, 0));
        Assert.That(batch.Entries, Is.Empty);
    }

    [Test]
    public void MissingIdIsNotSubstitutedAndUnknownMoneyIsNotZero()
    {
        Assert.Throws<InvalidDataException>(() => Page(1, 1, 1, ""));
        var json = JsonSerializer.SerializeToElement(new { response = new { current_page = 1, last_page = 1, total = 1, data = new[] { new { uid = "id" } } } });
        var row = DonateStreamHistoryPage.Parse(json).Entries.Single();
        Assert.That(row.Amount, Is.Null);
        Assert.That(row.IsManual, Is.Null);
    }

    [Test]
    public void CorruptJournalIsNotReplaced()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "broken");
            Assert.Throws<JsonException>(() => DonateStreamHistoryJournal.Merge(path, Page(1, 1, 1, "new").Entries));
            Assert.That(File.ReadAllText(path), Is.EqualTo("broken"));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".lock");
        }
    }
}

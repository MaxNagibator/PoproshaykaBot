using PoproshaykaBot.Core.Donations;

namespace PoproshaykaBot.Core.Tests.Donations;

[TestFixture]
public sealed class DonateStreamHistorySyncTests
{
    private string _directory = null!;
    private DonateStreamArchive _archive = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory().FullName;
        _archive = new(_directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    private static DonateStreamHistoryPage Page(int page, int last, string id) =>
        new(page, last, last, [new(id, null, null, null, null, null)]);

    [Test]
    public async Task ReadsAllPagesInOrderAndRepeatAddsNothing()
    {
        var requested = new List<int>();
        Task<(string, DonateStreamHistoryPage)> Read(int number, CancellationToken token)
        {
            requested.Add(number);
            return Task.FromResult(("owner", Page(number, 2, $"id-{number}")));
        }
        var first = await DonateStreamHistorySync.RunAsync(_archive, Read, null, CancellationToken.None);
        var repeat = await DonateStreamHistorySync.RunAsync(_archive, Read, null, CancellationToken.None);
        Assert.That(requested, Is.EqualTo(new[] { 1, 2, 1, 2 }));
        Assert.That(first.Added, Is.EqualTo(2));
        Assert.That(repeat.Added, Is.Zero);
        Assert.That(_archive.Read(first.Account).Select(row => row.Uid), Is.EquivalentTo(new[] { "id-1", "id-2" }));
    }

    [Test]
    public async Task LateLastPageAfterCancellationCannotOverwriteRetry()
    {
        using var attempt = new CancellationTokenSource();
        var late = new TaskCompletionSource<(string, DonateStreamHistoryPage)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = DonateStreamHistorySync.RunAsync(_archive, (page, _) => page == 1
            ? Task.FromResult(("owner", Page(1, 2, "old-first"))) : late.Task, null, attempt.Token);
        await attempt.CancelAsync();
        var retry = await DonateStreamHistorySync.RunAsync(_archive,
            (_, _) => Task.FromResult(("owner", Page(1, 1, "retry"))), null, CancellationToken.None);
        late.SetResult(("owner", Page(2, 2, "old-last")));
        Assert.CatchAsync<OperationCanceledException>(async () => await old);
        Assert.That(_archive.Read(retry.Account).Select(row => row.Uid), Is.EqualTo(new[] { "retry" }));
    }

    [Test]
    public async Task OwnerChangeOnSecondPageLeavesExistingJournalUntouched()
    {
        var previous = await DonateStreamHistorySync.RunAsync(_archive,
            (_, _) => Task.FromResult(("owner", Page(1, 1, "saved"))), null, CancellationToken.None);
        Assert.ThrowsAsync<InvalidDataException>(() => DonateStreamHistorySync.RunAsync(_archive,
            (page, _) => Task.FromResult((page == 1 ? "owner" : "other", Page(page, 2, $"new-{page}"))), null, CancellationToken.None));
        Assert.That(_archive.Accounts(), Is.EqualTo(new[] { previous.Account }));
        Assert.That(_archive.Read(previous.Account).Select(row => row.Uid), Is.EqualTo(new[] { "saved" }));
    }

    [Test]
    public async Task PinnedImportRejectsOtherOwnerBeforeSecondRequestOrWrite()
    {
        var saved = await DonateStreamHistorySync.RunAsync(_archive,
            (_, _) => Task.FromResult(("owner", Page(1, 1, "saved"))), null, CancellationToken.None);
        var requested = new List<int>();
        Assert.ThrowsAsync<DonateStreamAccountMismatchException>(() => DonateStreamHistorySync.RunAsync(_archive, (page, _) =>
        {
            requested.Add(page);
            return Task.FromResult(("other", Page(page, 2, $"other-{page}")));
        }, saved.Account, CancellationToken.None));
        Assert.That(requested, Is.EqualTo(new[] { 1 }));
        Assert.That(_archive.Accounts(), Is.EqualTo(new[] { saved.Account }));
        Assert.That(_archive.Read(saved.Account).Single().Uid, Is.EqualTo("saved"));
    }
}

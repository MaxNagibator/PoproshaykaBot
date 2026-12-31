using System.IO;
using KeepShell.Testing;
using PoproshaykaBot.Core.Donations;
using PoproshaykaBot.Wpf.ViewModels;

namespace PoproshaykaBot.Wpf.Tests.Donations;

[TestFixture]
public sealed class DonationsPageTests
{
    private string _root = null!;
    private DonateStreamArchive _archive = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory().FullName;
        _archive = new(_root);
        _preferences = new();
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private DonateStreamImport Import(string owner, string message)
    {
        var batch = new DonateStreamHistoryBatch();
        batch.Add(owner, new(1, 1, 1, [new("same-uid", "2026-12-10", "Имя", message, 10m, true)]));
        return _archive.Save(batch);
    }

    private MemorySettings _preferences = null!;
    private DonationsPageViewModel CreatePage(Func<DonateStreamImport?> import) => new(_archive, import, new ShellPreferences(_preferences), new((_,_,_,ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));

    [Test]
    public void CabinetReaderIsEmbeddedInReleaseHost()
    {
        using var script = typeof(DonationsPageViewModel).Assembly.GetManifestResourceStream("DonateStream.History.js");
        Assert.That(script, Is.Not.Null);
    }

    [Test]
    public async Task SingleImportedAccountResumesSilentlyAndExplicitStopSurvivesRestart()
    {
        var saved = Import("owner", "Донат");
        DonationsPageViewModel WithoutLogin() => CreatePage(() => throw new AssertionException("Не должно быть окна входа"));
        using var page = WithoutLogin();
        await page.RestoreLiveAsync(CancellationToken.None);
        Assert.That(page.Live.Account, Is.EqualTo(saved.Account));
        Assert.That(page.Live.IsActive, Is.True);
        await page.DisconnectLiveCommand.ExecuteAsync(null);
        using var next = WithoutLogin();
        await next.RestoreLiveAsync(CancellationToken.None);
        Assert.That(next.Live.IsActive, Is.False);
    }

    [Test]
    public async Task FirstLoginStartsLiveAndMultipleArchivesWithoutAPinDoNotGuessAnAccount()
    {
        Import("one", "Первый");
        var second = Import("two", "Второй");
        using var page = CreatePage(() => second);
        await page.RestoreLiveAsync(CancellationToken.None);
        Assert.That(page.Live.IsActive, Is.False);
        await page.ConnectLiveCommand.ExecuteAsync(null);
        Assert.That(page.Live.Account, Is.EqualTo(second.Account));
        Assert.That(page.Live.IsActive, Is.True);
        await page.Live.StopAsync();
        using var next = CreatePage(() => throw new AssertionException("Повторный вход не нужен"));
        await next.RestoreLiveAsync(CancellationToken.None);
        Assert.That(next.Live.Account, Is.EqualTo(second.Account));
        await next.Live.StopAsync();
    }

    [Test]
    public async Task OfflineReadDoesNotOpenCabinetAndSeparatesAccounts()
    {
        var one = Import("owner-one", "Первый аккаунт");
        var two = Import("owner-two", "Второй аккаунт");
        var page = CreatePage(() => throw new AssertionException("Кабинет не должен открываться без команды"));
        await page.LoadAsync(one.Account);
        Assert.That(page.Accounts, Has.Count.EqualTo(2));
        Assert.That(page.Entries.Single().Message, Is.EqualTo("Первый аккаунт"));
        await page.LoadAsync(two.Account);
        Assert.That(page.SelectedAccount?.Key, Is.EqualTo(two.Account));
        Assert.That(page.Entries.Single().Message, Is.EqualTo("Второй аккаунт"));
    }

    [Test]
    public async Task UpdateSelectsImportedAccountAndRepeatDoesNotDuplicateMessage()
    {
        var old = Import("other", "Другой аккаунт");
        using var page = CreatePage(() => Import("owner", "Новый донат"));
        await page.LoadAsync(old.Account);
        await page.SynchronizeCommand.ExecuteAsync(null);
        Assert.That(page.Status, Does.Contain("Новых: 1"));
        Assert.That(page.Entries.Single().Message, Is.EqualTo("Новый донат"));
        await page.SynchronizeCommand.ExecuteAsync(null);
        Assert.That(page.Status, Does.Contain("Новых: 0"));
        Assert.That(page.Entries, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AccountNameSurvivesRestartAndStartupFollowsTheChosenCabinet()
    {
        var first = Import("one", "Первый") with { DisplayName = "Канал стримера" };
        using var page = CreatePage(() => first);
        await page.SynchronizeCommand.ExecuteAsync(null);
        Assert.That(page.SelectedAccount?.Label, Is.EqualTo("Канал стримера"));
        page.StartupCatchUpEnabled = true;
        var second = Import("two", "Второй");
        using var next = CreatePage(() => null);
        await next.LoadAsync(second.Account);
        Assert.That(next.Accounts.Single(x => x.Key == first.Account).Label, Is.EqualTo(first.DisplayName));
        Assert.That(next.SelectedAccount?.Label, Does.StartWith("Кабинет без имени"));
        Assert.That(next.StartupCatchUpEnabled, Is.False);
        next.StartupCatchUpEnabled = true;
        await next.LoadAsync(first.Account);
        Assert.That(next.StartupCatchUpEnabled, Is.False);
        Assert.That(new ShellPreferences(_preferences).DonateStreamStartupAccount, Is.EqualTo(second.Account));
    }

    [Test]
    public async Task CancelKeepsOfflineHistoryAndEmptyAccountIsReadable()
    {
        var batch = new DonateStreamHistoryBatch();
        batch.Add("empty", new(1, 1, 0, []));
        var empty = _archive.Save(batch);
        var page = CreatePage(() => null);
        await page.LoadAsync(empty.Account);
        await page.SynchronizeCommand.ExecuteAsync(null);
        Assert.That(page.SelectedAccount?.Key, Is.EqualTo(empty.Account));
        Assert.That(page.Entries, Is.Empty);
        Assert.That(page.PlaceholderHeading, Is.EqualTo("Сохранённых донатов нет"));
    }

    [Test]
    public async Task StartupWithoutOptInDoesNotOpenAnyCabinet()
    {
        var page = CreatePage(() => throw new AssertionException("Окно не должно открыться"));
        await page.CatchUpOnStartupAsync((_, _) => throw new AssertionException("Не должно быть запроса"), CancellationToken.None);
        Assert.That(page.StartupStatus, Is.Empty);
        Assert.That(_archive.Accounts(), Is.Empty);
    }

    [Test]
    public async Task RestartReadsPinnedAccountOnceAndKeepsSelectedArchive()
    {
        var enabled = Import("one", "Первый аккаунт");
        var other = Import("two", "Другой аккаунт");
        var page = CreatePage(() => null);
        await page.LoadAsync(enabled.Account);
        page.StartupCatchUpEnabled = true;
        var restart = CreatePage(() => throw new AssertionException("Окно не должно открыться"));
        await restart.LoadAsync(other.Account);
        var calls = 0;
        async Task<DonateStreamImport> ReadAsync(string account, CancellationToken token)
        {
            Assert.That(account, Is.EqualTo(enabled.Account));
            calls++;
            return await DonateStreamHistorySync.RunAsync(_archive, (_, _) => Task.FromResult(("one",
                new DonateStreamHistoryPage(1, 1, 1, [new("missed", null, null, "За время простоя", null, null)]))), account, token);
        }
        await restart.CatchUpOnStartupAsync(ReadAsync, CancellationToken.None);
        await restart.CatchUpOnStartupAsync(ReadAsync, CancellationToken.None);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(restart.StartupStatus, Does.Contain("Новых записей: 1"));
        Assert.That(restart.Entries.Single().Message, Is.EqualTo("Другой аккаунт"));
        await restart.LoadAsync(enabled.Account);
        Assert.That(restart.Entries.Select(row => row.Uid), Does.Contain("missed"));
    }

    [Test]
    public async Task DisablingInFlightReadCancelsAndAllowsManualRetry()
    {
        var saved = Import("owner", "Сохранено");
        var page = CreatePage(() => null);
        await page.LoadAsync(saved.Account);
        page.StartupCatchUpEnabled = true;
        var task = page.CatchUpOnStartupAsync(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return saved;
        }, CancellationToken.None);
        Assert.That(page.SynchronizeCommand.CanExecute(null), Is.False);
        page.StartupCatchUpEnabled = false;
        await task;
        Assert.That(page.SynchronizeCommand.CanExecute(null), Is.True);
        Assert.That(CreatePage(() => null).StartupCatchUpEnabled, Is.False);
        Assert.That(page.Entries.Single().Message, Is.EqualTo("Сохранено"));
    }

    [Test]
    public async Task FailedBackgroundReadSurvivesPageLoadWithoutOpeningLogin()
    {
        var saved = Import("one", "Сохранено");
        var page = CreatePage(() => throw new AssertionException("Окно не должно открыться"));
        await page.LoadAsync(saved.Account);
        page.StartupCatchUpEnabled = true;
        await page.CatchUpOnStartupAsync((_, _) => throw new DonateStreamAccountMismatchException(), CancellationToken.None);
        await page.LoadAsync();
        Assert.That(page.StartupStatus, Does.Contain("другой аккаунт"));
        Assert.That(page.Entries.Single().Message, Is.EqualTo("Сохранено"));
    }
}

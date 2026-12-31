using PoproshaykaBot.Wpf.Views.Tiles;

namespace PoproshaykaBot.Wpf.Tests.Tiles;

[TestFixture]
public sealed class ChatBrowserLifetimeTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Освобождение_закрывает_вход_и_ждёт_текущую_приостановку(bool suspendFails)
    {
        var lifetime = new ChatBrowserLifetime();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var pending = lifetime.SuspendAsync(async () =>
        {
            events.Add("приостановка");
            await finish.Task;
            events.Add("конец приостановки");
            if (suspendFails)
            {
                throw new InvalidOperationException();
            }
        });

        Task SuspendAgain() => lifetime.SuspendAsync(() =>
        {
            events.Add("лишняя приостановка");
            return Task.CompletedTask;
        });

        await SuspendAgain();
        lifetime.Release(() => events.Add("освобождение"));
        await SuspendAgain();
        Assert.That(events, Is.EqualTo(new[] { "приостановка" }));

        finish.SetResult();
        if (suspendFails)
        {
            await Assert.ThatAsync(() => pending, Throws.TypeOf<InvalidOperationException>());
        }
        else
        {
            await pending;
        }

        await SuspendAgain();
        lifetime.Release(() => events.Add("лишнее освобождение"));
        Assert.That(events, Is.EqualTo(new[] { "приостановка", "конец приостановки", "освобождение" }));
    }

    [Test]
    public async Task Свободный_браузер_освобождается_сразу()
    {
        var lifetime = new ChatBrowserLifetime();
        var disposed = false;

        lifetime.Release(() => disposed = true);

        Assert.That(disposed, Is.True);
        await lifetime.SuspendAsync(() => throw new AssertionException("Приостановка после освобождения"));
    }
}

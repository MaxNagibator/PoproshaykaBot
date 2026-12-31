using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using KeepShell.Testing;
using KeepShell.Services.Platform;
using PoproshaykaBot.Core.Donations;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.Views;

namespace PoproshaykaBot.Wpf.Tests.Donations;

[TestFixture]
public sealed class DonateStreamLiveFeedTests
{
    [Test]
    public async Task ReconnectKeepsRowsAndStopCancelsFurtherRetries()
    {
        var attempts = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = new DonateStreamHistoryEntry("message-1", null, "Тест", "Событие", 30m, true);
        async Task ListenAsync(string _, Action<string?> connected, Action<DonateStreamHistoryEntry> arrived, CancellationToken ct)
        {
            connected("Стример");
            arrived(row);
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException();
            ready.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        using var feed = new DonateStreamLiveFeed(ListenAsync);
        feed.Start("test");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await feed.StopAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(feed.IsActive, Is.False);
            Assert.That(attempts, Is.EqualTo(2));
            Assert.That(feed.Rows.Select(x => x.Uid), Is.EqualTo(new[] { "message-1" }));
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void LiveArrivalKeepsSelectedDonationInViewAmongMessagesOfDifferentHeights()
    {
        TestResources.Ensure();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var page = new DonationsPageViewModel(new DonateStreamArchive(root.FullName),
                () => throw new AssertionException("Не запрашивали кабинет"), new ShellPreferences(new MemorySettings()),
                new((_, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));
            var rows = page.Live.Rows;
            for (var index = 0; index < 200; index++)
            {
                var message = string.Join(" ", Enumerable.Repeat($"Сообщение {index} для проверки прокрутки.", 1 + index % 6));
                rows.Add(new($"entry-{index}", "23.09.2026 15:47", $"Имя {index}", message,
                    index % 3 == 0 ? 1_000_000.55m + index : index * 2, index % 5 == 1));
            }

            var view = new DonationsPageView { DataContext = page };
            using var host = VisualTestHost.Show(new Window { Content = view }, 970, 1050);
            var list = (ListBox)view.FindName("History");
            // Измерение соседей меняет ширину суммы и перенос текста по кругу.
            Assert.That(VirtualizingPanel.GetCacheLength(list), Is.EqualTo(new VirtualizationCacheLength(0)));
            var reading = rows[44];
            list.SelectedItem = reading;
            list.ScrollIntoView(rows[47]);
            host.Settle();
            Assert.That(list.ItemContainerGenerator.ContainerFromItem(reading), Is.Not.Null);

            rows.Insert(0, new("new", "23.09.2026 15:48", "Новый участник", "Спасибо", 9m, false));
            rows.RemoveAt(rows.Count - 1);
            host.Settle();

            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(reading);
            Assert.That(row, Is.Not.Null);
            Assert.That(row.DataContext, Is.SameAs(reading));
            Assert.That(list.SelectedItem, Is.SameAs(reading));
            Assert.That(row.TranslatePoint(new Point(), list).Y, Is.InRange(0, list.ActualHeight - row.ActualHeight));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void LiveArrivalKeepsPartiallyReadDonationWhenFeedDropsOldestRow()
    {
        TestResources.Ensure();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var page = new DonationsPageViewModel(new DonateStreamArchive(root.FullName),
                () => throw new AssertionException("Не запрашивали кабинет"), new ShellPreferences(new MemorySettings()),
                new((_, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));
            var rows = page.Live.Rows;
            for (var index = 0; index < 200; index++)
            {
                var message = string.Join(" ", Enumerable.Repeat($"Сообщение {index} для проверки прокрутки.", 1 + index % 6));
                rows.Add(new($"entry-{index}", "23.09.2026 15:47", $"Имя {index}", message, index, false));
            }

            var view = new DonationsPageView { DataContext = page };
            using var host = VisualTestHost.Show(new Window { Content = view }, 940, 640);
            host.Settle();
            var list = (ListBox)view.FindName("History");
            var reading = rows[44];
            list.ScrollIntoView(reading);
            host.Settle();

            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(reading);
            DependencyObject ancestor = row;
            while (ancestor is not ScrollContentPresenter)
            {
                ancestor = VisualTreeHelper.GetParent(ancestor);
            }

            var viewport = (ScrollContentPresenter)ancestor;
            var scroll = (ScrollViewer)viewport.TemplatedParent;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + row.TranslatePoint(default, viewport).Y + 10);
            host.Settle();
            row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(reading);
            var top = row.TranslatePoint(default, viewport).Y;
            Assert.That(top, Is.EqualTo(-10).Within(0.5));

            rows.Insert(0, new("new", "23.09.2026 15:48", "Новый участник", "Спасибо", 9m, false));
            rows.RemoveAt(rows.Count - 1);
            host.Settle();

            row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(reading);
            Assert.That(row, Is.Not.Null);
            Assert.That(row.TranslatePoint(default, viewport).Y, Is.EqualTo(top).Within(0.5));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void SwitchingToHistoryDoesNotMixLiveRowsIntoTheArchive()
    {
        TestResources.Ensure();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var archive = new DonateStreamArchive(root.FullName);
            var batch = new DonateStreamHistoryBatch();
            batch.Add("account", new(1, 1, 1, [new("history", "2026-12-10", "Тест", "Из истории", 30m, true)]));
            var saved = archive.Save(batch);
            var prefs = new ShellPreferences(new MemorySettings()) { DonateStreamStartupAccount = saved.Account };
            prefs.SetDonateStreamAccountName(saved.Account, "Канал стримера");
            using var page = new DonationsPageViewModel(archive, () => throw new AssertionException("Не запрашивали кабинет"), prefs, new((_,_,_,ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));
            var view = new DonationsPageView { DataContext = page };
            var window = new Window { Content = view };
            OffScreenWindow.Prepare(window, 900, 600);
            try
            {
                window.Show();
                var list = (ListBox)view.FindName("History");
                var past = (RadioButton)view.FindName("Past");
                var live = (RadioButton)view.FindName("New");
                Assert.That(list.ItemsSource, Is.SameAs(page.Live.Rows));
                past.IsChecked = true;
                VisualTestHost.Run(() => page.LoadAsync());
                window.Dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
                Assert.That(list.ItemsSource, Is.SameAs(page.Entries));
                Assert.That(((CheckBox)view.FindName("StartupCatchUp")).IsChecked, Is.True);
                window.UpdateLayout();
                TestResources.CaptureAccountLayout(view, "donations-history-account", 900, 600);
                page.Live.Rows.Add(new("event", null, "Тест", "Из сокета", 30m, true));
                Assert.That(list.Items.OfType<DonateStreamHistoryEntry>().Any(row => row.Uid == "event"), Is.False);
                live.IsChecked = true;
                window.UpdateLayout();
                Assert.That(list.Items.OfType<DonateStreamHistoryEntry>().Single().Message, Is.EqualTo("Из сокета"));
                TestResources.CaptureAccountLayout(view, "donations-live", 900, 600);
                Assert.That(archive.Read(archive.Accounts().Single()).Single().Message, Is.EqualTo("Из истории"));
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }
}

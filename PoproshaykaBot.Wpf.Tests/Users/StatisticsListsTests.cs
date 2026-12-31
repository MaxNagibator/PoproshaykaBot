using KeepShell.Testing;
using KeepShell.Services;
using KeepShell.Services.Modal;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Users;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.Views;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PoproshaykaBot.Wpf.Tests.Users;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
public class StatisticsListsTests
{
    private const double Tolerance = 0.5;
    private const double StripeWidth = 3;

    private static readonly DateTimeOffset Start = new(new DateTime(2026, 9, 1, 18, 0, 0, DateTimeKind.Local));
    private static readonly Size FullHd = new(1660, 1000);

    private static readonly string[] Dictionaries =
    [
        "pack://application:,,,/KeepShell;component/Resources/Themes/Light.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Themes/Tokens.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Converters.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Styles/Controls.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Infrastructure/Converters/AppConverters.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/TableStyles.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/RatingStyles.xaml",
    ];

    private string _directory = null!;

    [OneTimeSetUp]
    public void EnsureApplication()
    {
        TestResources.Ensure(Dictionaries);
    }

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "poproshayka-lists-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public void Возврат_к_тому_же_зрителю_снова_показывает_его_строку()
    {
        using var page = CreateUsersPage(80);
        var view = new UserStatisticsPageView { DataContext = page };
        var parent = new Border { Child = view };
        using var host = VisualTestHost.Show(new Window { Content = parent }, 1024, 640);
        host.Settle();
        var list = (ListBox)view.FindName("RatingList")!;
        Assert.That(page.TrySelect("79"), Is.True);
        host.Settle();
        list.ScrollIntoView(list.Items[0]);
        host.Settle();
        Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow!), Is.Null);

        parent.Visibility = Visibility.Collapsed;
        Assert.That(page.TrySelect("79"), Is.True);
        parent.Visibility = Visibility.Visible;
        host.Settle();

        Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow!), Is.Not.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Обновление_зрителя_сохраняет_неизменные_ступени_ранга(bool expanded)
    {
        var statistics = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        using var page = CreateUsersPage(80, statistics);
        var view = new UserStatisticsPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, 1024, 640);
        Assert.That(page.TrySelect("12"), Is.True);
        page.IsRankLadderExpanded = expanded;
        host.Settle();
        var ladder = (ItemsControl)view.FindName("RankLadder")!;
        var container = ladder.ItemContainerGenerator.ContainerFromIndex(0);
        Assert.That(container, Is.Not.Null);
        var selected = page.SelectedRow!;

        statistics.TrackMessage(new(StreamingPlatform.Twitch, "1001"), selected.Key, selected.Name);
        page.RefreshCommand.Execute(null);
        host.Settle();

        Assert.That(page.SelectedRow!.MessageCount, Is.EqualTo(selected.MessageCount + 1));
        Assert.That(ladder.Items.Cast<UserRankLadderStep>(), Is.EqualTo(page.SelectedRow.RankLadder!.Arrange(expanded)));
        Assert.That(ladder.ItemContainerGenerator.ContainerFromIndex(0), Is.SameAs(container));
        page.FilterText = "несуществующий";
        Assert.That(ladder.Items, Is.Empty);
    }

    [TestCase(15)]
    [TestCase(-15)]
    public async Task Обновление_зрителя_сохраняет_позицию_списка_и_канал_начисления(int delta)
    {
        var statistics = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        await using var saver = new StatisticsAutoSaver([], [], NullLogger<StatisticsAutoSaver>.Instance);
        using var page = CreateUsersPage(80, statistics, saver);
        var user = page.Users[0];
        var first = new ChannelKey(StreamingPlatform.Twitch, "1001");
        var second = new ChannelKey(StreamingPlatform.Twitch, "1002");
        statistics.TrackMessage(first, user.Key, user.Name);
        statistics.TrackMessage(second, user.Key, user.Name);
        page.RefreshCommand.Execute(null);

        var view = new UserStatisticsPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, 1024, 640);
        host.Settle();
        var list = (ListBox)view.FindName("RatingList")!;
        Assert.That(page.TrySelect(user.Key), Is.True);
        host.Settle();
        var chosen = page.SelectedAdjustmentTarget!.Target.AsChannelKey == first ? second : first;
        var other = chosen == first ? second : first;
        var channels = Descendants<ComboBox>(view).Single(box => box.ItemsSource == page.AdjustmentTargetOptions);
        channels.SetCurrentValue(ComboBox.SelectedItemProperty, page.AdjustmentTargetOptions.Single(t => t.Target.AsChannelKey == chosen));
        var messages = page.SelectedRow!.MessageCount;
        page.AdjustmentText = delta.ToString(UiCulture.Russian);
        var reading = list.Items[40];
        list.ScrollIntoView(reading);
        host.Settle();
        var scroll = Descendants<ScrollViewer>(list).First();
        var offset = scroll.VerticalOffset;
        var top = VisibleItemTop(list, reading);
        Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow), Is.Null);
        Assert.That(page.SelectedAdjustmentTarget?.Target.AsChannelKey, Is.EqualTo(chosen));

        statistics.TrackMessage(other, user.Key, user.Name);
        page.RefreshCommand.Execute(null);
        host.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.SelectedRow?.Key, Is.EqualTo(user.Key));
            Assert.That(page.SelectedRow?.MessageCount, Is.EqualTo(messages + 1));
            Assert.That(page.SelectedAdjustmentTarget?.Target.AsChannelKey, Is.EqualTo(chosen));
            Assert.That(channels.SelectedItem, Is.EqualTo(page.SelectedAdjustmentTarget));
            Assert.That(list.SelectedItem, Is.SameAs(page.SelectedRow));
            Assert.That(scroll.VerticalOffset, Is.EqualTo(offset).Within(Tolerance));
            Assert.That(VisibleItemTop(list, reading), Is.EqualTo(top).Within(Tolerance));

            var updates = new List<string?>();
            page.PropertyChanged += (_, e) => updates.Add(e.PropertyName);
            await page.ApplyAdjustmentCommand.ExecuteAsync(null);
            Assert.That(updates.Count(name => name == nameof(page.VisibleCountText)), Is.EqualTo(1));
            var applied = statistics.FindViewerById(StatisticsSlice.ForChannel(chosen), user.Key)!;
            var untouched = statistics.FindViewerById(StatisticsSlice.ForChannel(other), user.Key)!;
            Assert.That(applied.Points, Is.EqualTo(1 + delta));
            Assert.That(untouched.Points, Is.EqualTo(2));
            Assert.That(page.SelectedAdjustmentTarget?.Target.AsChannelKey, Is.EqualTo(chosen));
            page.SortByCommand.Execute(UserStatisticsSortKey.Points);
            host.Settle();
            Assert.That(page.SelectedAdjustmentTarget?.Target.AsChannelKey, Is.EqualTo(chosen));

            var next = page.Users[40];
            Assert.That(page.TrySelect(next.Key), Is.True);
            statistics.TrackMessage(first, next.Key, next.Name);
            page.RefreshCommand.Execute(null);
            host.Settle();
            Assert.That(page.SelectedRow?.Key, Is.EqualTo(next.Key));
            Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow!), Is.Not.Null);
            page.FilterText = "несуществующий";
            Assert.That(page.SelectedAdjustmentTarget, Is.Null);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Обновление_выбранного_эфира_не_прокручивает_список_обратно(bool cards)
    {
        using var page = CreateStreamsPage(out var store, Enumerable.Range(0, 60).Select(index => Session(index, segments: 1)).ToArray());
        page.ShowHidden = true;
        page.IsCardsView = cards;
        var view = new StreamHistoryPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, 970, 920);
        host.Settle();
        var list = (ListBox)view.FindName(cards ? "SessionCards" : "SessionsList")!;
        page.TrySelectAt(0);
        host.Settle();
        var id = page.SelectedRow!.Source.Id;
        var reading = list.Items[35];
        list.ScrollIntoView(reading);
        host.Settle();
        var scroll = Descendants<ScrollViewer>(list).First();
        var offset = scroll.VerticalOffset;
        var top = VisibleItemTop(list, reading);
        Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow), Is.Null);

        Assert.That(store.TrySetHidden(id, true), Is.True);
        page.RefreshCommand.Execute(null);
        host.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.SelectedRow?.Source.Id, Is.EqualTo(id));
            Assert.That(page.SelectedRow?.IsHidden, Is.True);
            Assert.That(list.SelectedItem, Is.SameAs(page.SelectedRow));
            Assert.That(scroll.VerticalOffset, Is.EqualTo(offset).Within(Tolerance));
            Assert.That(VisibleItemTop(list, reading), Is.EqualTo(top).Within(Tolerance));
        }

        page.TrySelectAt(1);
        var next = page.SelectedRow!.Source.Id;
        Assert.That(store.TrySetHidden(next, true), Is.True);
        page.RefreshCommand.Execute(null);
        host.Settle();
        Assert.That(page.SelectedRow?.Source.Id, Is.EqualTo(next));
        Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow!), Is.Not.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Новый_эфир_сохраняет_положение_читаемой_строки(bool cards)
    {
        using var page = CreateStreamsPage(out var store, Enumerable.Range(0, 60).Select(index => Session(index, segments: 1)).ToArray());
        page.IsCardsView = cards;
        var view = new StreamHistoryPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, 970, 920);
        host.Settle();

        var list = (ListBox)view.FindName(cards ? "SessionCards" : "SessionsList")!;
        var scroll = Descendants<ScrollViewer>(list).First();
        scroll.ScrollToVerticalOffset(800);
        host.Settle();
        var viewport = Descendants<ScrollContentPresenter>(list).First();
        var visible = list.Items.Cast<StreamSessionRowViewModel>()
            .Select(item => (Item: item, Row: list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem))
            .Where(item => item.Row is not null)
            .Select(item => (item.Item, Top: item.Row!.TranslatePoint(default, viewport).Y, item.Row!.ActualHeight))
            .First(item => item.Top >= -Tolerance && item.Top + item.ActualHeight <= viewport.ActualHeight + Tolerance);

        Assert.That(store.TryAppend(Session(60, segments: 1)), Is.True);
        page.RefreshCommand.Execute(null);
        host.Settle();
        Assert.That(VisibleItemTop(list, visible.Item), Is.EqualTo(visible.Top).Within(Tolerance));

        scroll.ScrollToTop();
        host.Settle();
        Assert.That(store.TryAppend(Session(61, segments: 1)), Is.True);
        page.RefreshCommand.Execute(null);
        host.Settle();
        Assert.That(scroll.VerticalOffset, Is.Zero);
        Assert.That(list.SelectedItem, Is.Null);
        Assert.That(((StreamSessionRowViewModel)list.Items[0]).Source.StartedAt,
            Is.EqualTo(page.SortedSessions.Max(row => row.Source.StartedAt)));
    }

    [TestCase("SessionsList", false)]
    [TestCase("SessionCards", true)]
    public void Home_и_End_выбирают_первый_и_последний_эфир(string listName, bool cards)
    {
        using var page = CreateStreamsPage(Enumerable.Range(0, 60).Select(index => Session(index, segments: 1)).ToArray());
        page.IsCardsView = cards;
        var view = new StreamHistoryPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, 970, 920);
        host.Settle();
        var list = (ListBox)view.FindName(listName)!;

        foreach (var (key, index) in new[] { (Key.End, list.Items.Count - 1), (Key.Home, 0) })
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!, Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            list.RaiseEvent(args);
            host.Settle();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(page.SelectedRow, Is.SameAs(list.Items[index]));
                Assert.That(list.SelectedItem, Is.SameAs(page.SelectedRow));
                Assert.That(list.ItemContainerGenerator.ContainerFromIndex(index), Is.Not.Null);
            }
        }
    }

    [Test]
    public void Отложенный_поиск_завершается_до_перехода_из_истории_к_зрителю()
    {
        using var page = CreateUsersPage(80);
        var view = new UserStatisticsPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, 1024, 640);
        host.Settle();
        var search = (TextBox)view.FindName("SearchBox")!;
        search.SetCurrentValue(TextBox.TextProperty, "несуществующий");
        Assert.That(page.FilterText, Is.Empty);

        view.Visibility = Visibility.Collapsed;
        Assert.That(page.FilterText, Is.EqualTo(search.Text));
        Assert.That(page.TrySelect("79"), Is.True);
        view.Visibility = Visibility.Visible;
        host.Settle();

        Assert.That(search.Text, Is.Empty);
        Assert.That(page.SelectedRow?.UserId, Is.EqualTo("79"));
    }

    [TestCase(1660, 940)]
    [TestCase(970, 920)]
    public void При_возврате_в_историю_видны_выбранный_эфир_и_исходное_деление_панелей(int width, int height)
    {
        using var page = CreateStreamsPage(Enumerable.Range(0, 80).Select(index => Session(index, segments: 1)).ToArray());
        var view = new StreamHistoryPageView { DataContext = page };
        using var host = VisualTestHost.Show(new Window { Content = view }, width, height);
        host.Settle();
        var list = (ListBox)view.FindName("SessionsList")!;
        var grid = (Grid)view.FindName("PageGrid")!;
        var wide = grid.ColumnDefinitions.Count == 3;
        var original = wide ? grid.ColumnDefinitions[2].Width : grid.RowDefinitions[3].Height;
        if (wide)
        {
            grid.ColumnDefinitions[2].Width = new GridLength(original.Value + 48);
        }
        else
        {
            grid.RowDefinitions[3].Height = new GridLength(original.Value + 1, GridUnitType.Star);
        }

        list.SelectedIndex = list.Items.Count - 1;
        host.Settle();
        list.ScrollIntoView(list.Items[0]);
        host.Settle();
        Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow!), Is.Null);

        view.Visibility = Visibility.Collapsed;
        page.OnEnter();
        view.Visibility = Visibility.Visible;
        host.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wide ? grid.ColumnDefinitions[2].Width : grid.RowDefinitions[3].Height, Is.EqualTo(original));
            Assert.That(list.ItemContainerGenerator.ContainerFromItem(page.SelectedRow!), Is.Not.Null);
        }
    }

    [Test]
    public void Сортировка_рейтинга_переиспользует_контейнеры_строк()
    {
        var page = CreateUsersPage(80);
        var view = new UserStatisticsPageView { DataContext = page };

        Arrange(view);

        var list = (ListBox)view.FindName("RatingList")!;
        var before = Containers(list);

        page.SortByCommand.Execute(UserStatisticsSortKey.Name);
        Arrange(view);

        var after = Containers(list);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.Users[0].Name, Is.EqualTo("user-00"), "Сортировка по имени действительно переставила строки");
            Assert.That(before, Is.Not.Empty);
            Assert.That(after.Where(container => !before.Contains(container)), Is.Empty,
                "Сброс коллекции заново строил бы каждую видимую строку – это и было главной ценой сортировки");
        }
    }

    [Test]
    public void Сортировка_истории_переиспользует_контейнеры_строк()
    {
        var page = CreateStreamsPage(Enumerable.Range(0, 60).Select(index => Session(index, segments: 1)).ToArray());
        var view = new StreamHistoryPageView { DataContext = page };

        Arrange(view);

        var list = (ListBox)view.FindName("SessionsList")!;
        var before = Containers(list);

        page.SortByColumnCommand.Execute(StreamSortKey.Duration);
        Arrange(view);

        var after = Containers(list);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.Not.Empty);
            Assert.That(after.Where(container => !before.Contains(container)), Is.Empty);
        }
    }

    [Test]
    public void Пустой_список_и_возврат_всех_строк_публикуются_за_один_проход()
    {
        using var users = CreateUsersPage(80);
        using var streams = CreateStreamsPage(Session(1, 1), Session(2, 1), Session(3, 1));
        var usersCounts = new List<int>();
        var streamCounts = new List<int>();
        users.Users.CollectionChanged += (_, _) => usersCounts.Add(users.Users.Count);
        streams.SortedSessions.CollectionChanged += (_, _) => streamCounts.Add(streams.SortedSessions.Count);

        users.FilterText = "missing";
        users.FilterText = "still missing";
        users.FilterText = string.Empty;
        streams.SelectedPlatformFilter = PlatformFilterOption.AllOptions.First(static o => o.Platform == StreamingPlatform.YouTube);
        streams.SelectedPlatformFilter = PlatformFilterOption.All;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(usersCounts, Is.EqualTo(new[] { 0, 80 }));
            Assert.That(streamCounts, Is.EqualTo(new[] { 0, 3 }));
        }
    }

    [Test]
    public void Выбор_скрытого_двойным_фильтром_пользователя_пересобирает_список_за_один_проход()
    {
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory, "settings-dual.json"));
        var statistics = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var eventBus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);

        statistics.SeedPlatform(StreamingPlatform.Twitch,
        [
            new() { UserId = "1", Name = "twitchTarget", MessageCount = 50 },
        ]);
        statistics.SeedPlatform(StreamingPlatform.YouTube,
        [
            new() { UserId = "2", Name = "ytUser", MessageCount = 10 },
        ]);

        using var page = new UserStatisticsPageViewModel(
            statistics,
            null!,
            new UserRankService(settingsManager),
            new UserPointsManagementService(statistics, settingsManager, eventBus, NullLogger<UserPointsManagementService>.Instance),
            new FakeChannelProvider(),
            settingsManager,
            null!,
            eventBus,
            new MemorySettings(),
            Support.FakeAvatarCache.CreateProvider());

        page.SelectedPlatformFilter = PlatformFilterOption.AllOptions.First(static o => o.Platform == StreamingPlatform.YouTube);
        page.FilterText = "missing";

        var snapshots = new List<string[]>();
        page.Users.CollectionChanged += (_, _) => snapshots.Add(page.Users.Select(row => row.UserId).ToArray());

        var targetKey = new PlatformUserKey(StreamingPlatform.Twitch, "1");
        var selected = page.TrySelect(targetKey);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.True);
            Assert.That(page.SelectedPlatformFilter, Is.EqualTo(PlatformFilterOption.All));
            Assert.That(page.FilterText, Is.Empty);
            Assert.That(page.SelectedRow?.Key, Is.EqualTo(targetKey));
            Assert.That(snapshots, Is.EqualTo(new[] { new[] { "1", "2" } }),
                "Оба фильтра сбрасываются без промежуточного списка");
        }
    }

    [Test]
    public void Смена_места_вне_тройки_лидеров_не_дёргает_IsTopThree()
    {
        var page = CreateUsersPage(10);
        var rows = page.Users.ToList();
        var leaderNotifications = 0;
        var middlePositionNotifications = 0;
        var middleTopThreeNotifications = 0;

        var topRow = rows[0];
        var midRow = rows[4];

        topRow.PropertyChanged += (_, e) => leaderNotifications += e.PropertyName == nameof(UserStatisticsRowViewModel.IsTopThree) ? 1 : 0;
        midRow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UserStatisticsRowViewModel.Position))
            {
                middlePositionNotifications++;
            }
            else if (e.PropertyName == nameof(UserStatisticsRowViewModel.IsTopThree))
            {
                middleTopThreeNotifications++;
            }
        };

        UserStatisticsRanking.Arrange(rows, UserStatisticsSortKey.Points, descending: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(leaderNotifications, Is.EqualTo(1));
            Assert.That(middlePositionNotifications, Is.EqualTo(1));
            Assert.That(middleTopThreeNotifications, Is.Zero);
        }
    }

    [Test]
    public void Неактивный_режим_истории_отвязан_от_коллекции_и_переключение_сохраняет_выбор()
    {
        var page = CreateStreamsPage(Enumerable.Range(0, 30).Select(index => Session(index, segments: 1)).ToArray());
        var view = new StreamHistoryPageView { DataContext = page };
        Arrange(view);

        var tableList = (ListBox)view.FindName("SessionsList")!;
        var cardsList = (ListBox)view.FindName("SessionCards")!;
        var chosen = page.SortedSessions[10];
        page.SelectedRow = chosen;
        Arrange(view);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tableList.ItemsSource, Is.SameAs(page.SortedSessions));
            Assert.That(tableList.SelectedItem, Is.SameAs(chosen));
            Assert.That(cardsList.ItemsSource, Is.Null);
            Assert.That(cardsList.Items, Is.Empty);
        }

        page.IsCardsView = true;
        Arrange(view);
        var cardContainersBefore = Containers(cardsList);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.SelectedRow, Is.SameAs(chosen));
            Assert.That(cardsList.ItemsSource, Is.SameAs(page.SortedSessions));
            Assert.That(cardsList.SelectedItem, Is.SameAs(chosen));
            Assert.That(tableList.ItemsSource, Is.Null);
        }

        page.SortByColumnCommand.Execute(StreamSortKey.Duration);
        Arrange(view);
        var cardContainersAfter = Containers(cardsList);

        Assert.Multiple(() =>
        {
            Assert.That(cardContainersBefore, Is.Not.Empty);
            Assert.That(cardContainersAfter.Where(c => !cardContainersBefore.Contains(c)), Is.Empty);
            Assert.That(tableList.Items, Is.Empty);
        });

        page.IsTableView = true;
        Arrange(view);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.SelectedRow, Is.SameAs(chosen));
            Assert.That(tableList.SelectedItem, Is.SameAs(chosen));
        }
    }

    [TestCase("RatingList", "RatingHeader")]
    [TestCase("SessionsList", "SessionsHeader")]
    public void Таблица_сохраняет_ширины_шапки_без_фоновой_раскладки_соседних_строк(string listName, string headerName)
    {
        var rating = listName == "RatingList";
        using IDisposable page = rating
            ? CreateUsersPage(80)
            : CreateStreamsPage(Enumerable.Range(0, 60).Select(index => Session(index, segments: 1)).ToArray());
        FrameworkElement view = rating ? new UserStatisticsPageView() : new StreamHistoryPageView();
        view.DataContext = page;
        using var host = VisualTestHost.Show(new Window { Content = view }, 970, 920);
        host.Settle();

        var list = (ListBox)view.FindName(listName)!;
        var header = (Grid)view.FindName(headerName)!;
        var target = list.Items.Count / 2;
        list.ScrollIntoView(list.Items[target]);
        host.Settle();

        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(target)!;
        var grid = Descendants<Grid>(row).Single(grid => grid.ColumnDefinitions.Count == header.ColumnDefinitions.Count);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.DataContext, Is.SameAs(list.Items[target]));
            Assert.That(VirtualizingPanel.GetCacheLength(list), Is.EqualTo(new VirtualizationCacheLength(0)));
            Assert.That(header.ColumnDefinitions.Any(column => column.SharedSizeGroup != null), Is.True);
            for (var index = 0; index < header.ColumnDefinitions.Count; index++)
            {
                var column = header.ColumnDefinitions[index];
                if (column.SharedSizeGroup != null)
                {
                    Assert.That(grid.ColumnDefinitions[index].SharedSizeGroup, Is.EqualTo(column.SharedSizeGroup));
                    Assert.That(grid.ColumnDefinitions[index].ActualWidth, Is.EqualTo(column.ActualWidth).Within(Tolerance),
                        column.SharedSizeGroup);
                }
            }
        }
    }

    [TestCase(nameof(UserStatisticsPageView))]
    [TestCase(nameof(StreamHistoryPageView))]
    public void Каждый_список_страницы_прокручивается_пикселями(string viewName)
    {
        FrameworkElement view = string.Equals(viewName, nameof(UserStatisticsPageView), StringComparison.Ordinal)
            ? new UserStatisticsPageView { DataContext = CreateUsersPage(10) }
            : new StreamHistoryPageView { DataContext = CreateStreamsPage(Session(0, segments: 2), Session(1, segments: 1)) };

        Arrange(view);

        var lists = Descendants<ListBox>(view).ToList();

        Assert.That(lists, Is.Not.Empty);
        Assert.That(lists.Where(list => ScrollViewer.GetCanContentScroll(list) && VirtualizingPanel.GetScrollUnit(list) != ScrollUnit.Pixel)
                .Select(list => list.Name),
            Is.Empty,
            "Список, который прокручивает содержимое сам, обязан идти пикселями – иначе колесо двигает его целыми строками");
    }

    [TestCase(1)]
    [TestCase(12)]
    public void Карточки_сегментов_идут_по_высоте_содержимого(int segments)
    {
        var page = CreateStreamsPage(Session(0, segments));
        var view = new StreamHistoryPageView { DataContext = page };

        Arrange(view, FullHd);
        page.TrySelectAt(0);
        Arrange(view, FullHd);

        var list = (ListBox)view.FindName("SegmentCards")!;
        var card = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0)!;
        var stripe = Descendants<Border>(card).First(border => Math.Abs(border.Width - StripeWidth) < Tolerance);
        var viewer = Descendants<ScrollViewer>(list).First();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(card.ActualHeight, Is.EqualTo(card.DesiredSize.Height - card.Margin.Top - card.Margin.Bottom).Within(Tolerance),
                "Карточка сегмента не тянется на высоту списка");
            Assert.That(stripe.ActualHeight, Is.LessThan(card.ActualHeight), "Полоса слева – в пределах своей карточки");

            if (segments == 1)
            {
                Assert.That(card.ActualHeight, Is.LessThan(list.ActualHeight / 2), "Один сегмент – карточка, а не пустой растянутый блок");
            }
            else
            {
                Assert.That(viewer.ExtentHeight, Is.GreaterThan(viewer.ViewportHeight), "Много сегментов по-прежнему прокручиваются");
            }
        }
    }

    private static HashSet<ListBoxItem> Containers(ListBox list)
    {
        var containers = new HashSet<ListBoxItem>(ReferenceEqualityComparer.Instance);

        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem container)
            {
                containers.Add(container);
            }
        }

        return containers;
    }

    private static double VisibleItemTop(ListBox list, object item)
    {
        var viewport = Descendants<ScrollContentPresenter>(list).First();
        var row = list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem
            ?? throw new AssertionException("Читаемая строка исчезла после обновления");
        var top = row.TranslatePoint(new Point(), viewport).Y;
        Assert.That(row.DataContext, Is.SameAs(item));
        Assert.That(top, Is.LessThan(viewport.ActualHeight).And.GreaterThan(-row.ActualHeight));
        return top;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);

            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static void Arrange(FrameworkElement view)
    {
        Arrange(view, new(1024, 640));
    }

    private static void Arrange(FrameworkElement view, Size area)
    {
        view.Measure(area);
        view.Arrange(new(area));
        view.UpdateLayout();
    }

    private UserStatisticsPageViewModel CreateUsersPage(
        int count, UserStatisticsRepository? statistics = null, StatisticsAutoSaver? saver = null)
    {
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory, "settings.json"));
        statistics ??= new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var eventBus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);

        statistics.SeedPlatform(StreamingPlatform.Twitch, Enumerable.Range(0, count)
            .Select(index => new UserStatistics
            {
                UserId = index.ToString(UiCulture.Russian),
                Name = $"user-{(count - 1 - index):D2}",
                MessageCount = (ulong)(1000 - index),
            }));

        return new(
            statistics,
            saver!,
            new UserRankService(settingsManager),
            new UserPointsManagementService(statistics, settingsManager, eventBus, NullLogger<UserPointsManagementService>.Instance),
            new FakeChannelProvider(),
            settingsManager,
            new AdjustmentDialogs(),
            eventBus,
            new MemorySettings(),
            FakeAvatarCache.CreateProvider());
    }

    private sealed class AdjustmentDialogs : IDialogService
    {
        public void Info(string title, string message) { }
        public void Warning(string title, string message) => Assert.Fail(message);
        public void Error(string title, string message) => Assert.Fail(message);
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => throw new NotSupportedException();
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => throw new NotSupportedException();
        public bool Confirm(string title, string message, bool defaultYes = false) => throw new NotSupportedException();
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => throw new NotSupportedException();
    }

    private StreamHistoryPageViewModel CreateStreamsPage(params BroadcastRecord[] sessions)
    {
        return CreateStreamsPage(out _, sessions);
    }

    private StreamHistoryPageViewModel CreateStreamsPage(out BroadcastHistoryStore store, params BroadcastRecord[] sessions)
    {
        store = new BroadcastHistoryStore(
            null,
            Path.Combine(_directory, "broadcasts.json"),
            Path.Combine(_directory, "sessions.json"));

        foreach (var session in sessions)
        {
            store.TryAppend(session);
        }

        return new(
            store,
            new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance),
            new MemorySettings(),
            new GameBoxArtProvider(new FakeBoxArtCache(), NullLogger<GameBoxArtProvider>.Instance),
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance));
    }

    private static BroadcastRecord Session(int index, int segments)
    {
        var started = Start.AddDays(index);
        var length = TimeSpan.FromMinutes(30 + (index * 37 % 200));
        var parts = Enumerable.Range(0, segments)
            .Select(part => new StreamSessionSegment
            {
                StartedAt = started + (length * part / segments),
                EndedAt = started + (length * (part + 1) / segments),
                Title = "эфир",
                Game = part % 2 == 0 ? "Just Chatting" : "Minecraft",
                MessageCount = 10,
                PeakViewers = 5,
                AverageViewers = 3,
            })
            .ToList();

        return BroadcastRecord.FromTwitchSession(new StreamSessionRecord
        {
            Channel = "bobito217",
            StartedAt = started,
            EndedAt = started + length,
            Title = "эфир",
            Game = "Just Chatting",
            MessageCount = 100 + index,
            ChatterCount = 1,
            PeakViewers = 10 + index,
            AverageViewers = 5,
            Segments = parts,
        });
    }

    private sealed class FakeChannelProvider : IChannelProvider
    {
        public string? Channel => "test";
    }
}

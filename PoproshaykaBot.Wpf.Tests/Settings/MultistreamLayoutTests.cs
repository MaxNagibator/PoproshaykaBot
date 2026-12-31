using KeepShell.Bootstrap;
using KeepShell.Services;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using PoproshaykaBot.Wpf.Views;
using PoproshaykaBot.Wpf.Views.Settings;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PoproshaykaBot.Wpf.Tests.Settings;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
public sealed class MultistreamLayoutTests
{
    private static readonly string[] Dictionaries =
    [
        "pack://application:,,,/KeepShell;component/Resources/Themes/Dark.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Themes/Tokens.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Converters.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Styles/Controls.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Infrastructure/Converters/AppConverters.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/TableStyles.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/RatingStyles.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/PlatformIcons.xaml",
    ];

    private string _directory = null!;

    [OneTimeSetUp]
    public void EnsureApplication()
    {
        TestResources.Ensure(Dictionaries);
        RuntimeHelpers.RunModuleConstructor(typeof(MultistreamPageView).Module.ModuleHandle);
    }

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "poproshayka-ms-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        ApplyScale(FontScaleManager.DefaultScale);
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public async Task Reopening_channels_hides_previously_revealed_credentials()
    {
        await using var harness = CreateHarness();
        harness.Page.OpenPlatform(StreamingPlatform.YouTube);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        var view = new MultistreamPageView { DataContext = harness.Page };
        var parent = HostWithMainWindowFont(view);
        using var host = VisualTestHost.Show(new Window { Content = parent });
        host.Settle();

        var inputs = Descendants<KeepShell.Views.Controls.RevealableTextBox>(view).Where(input => input.IsVisible).ToArray();
        Assert.That(inputs, Is.Not.Empty);
        foreach (var input in inputs)
        {
            input.IsRevealed = true;
        }

        parent.Visibility = Visibility.Collapsed;
        parent.Visibility = Visibility.Visible;
        host.Settle();

        Assert.That(inputs.Select(input => input.IsRevealed), Is.All.False);
    }

    [TestCase(1660, 980, 1.0, Description = "1920x1080 wide")]
    [TestCase(1180, 800, 1.0, Description = "1440x900 wide")]
    [TestCase(1020, 700, 1.0, Description = "1280x800 wide")]
    [TestCase(940, 700, 1.0, Description = "1200x780 narrow-wide threshold")]
    [TestCase(840, 620, 1.0, Description = "1100x720 default window")]
    [TestCase(764, 540, 1.0, Description = "1024x640 compact")]
    [TestCase(1020, 700, 1.6, Description = "1280x800 scale 1.6")]
    [TestCase(1660, 980, 1.6, Description = "1920x1080 scale 1.6 wide")]
    public async Task Multistream_cards_and_channel_rows_do_not_clip_at_supported_sizes(double width, double height, double scale)
    {
        ApplyScale(scale);
        await using var harness = CreateHarness();
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        ArrangeWithResponsivePass(host, view, new(width, height));

        var masterPane = (ScrollViewer)view.FindName("MasterPane")!;
        var platformCards = (ListBox)view.FindName("PlatformCards")!;
        var detailScroll = (ScrollViewer)view.FindName("DetailScroll")!;
        var automationButton = Descendants<Button>(masterPane)
            .Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "MultistreamOpenAutomation");

        Assert.Multiple(() =>
        {
            var masterInView = masterPane.TransformToAncestor(view).TransformBounds(new(masterPane.RenderSize));
            var detailInView = detailScroll.TransformToAncestor(view).TransformBounds(new(detailScroll.RenderSize));
            Assert.That(masterInView.Bottom, Is.LessThanOrEqualTo(detailInView.Top + 0.5),
                $"MasterPane должен располагаться над DetailScroll при {width}x{height} @ {scale}: MasterBottom={masterInView.Bottom:F1}, DetailTop={detailInView.Top:F1}");
            Assert.That(masterInView.Width, Is.EqualTo(view.ActualWidth).Within(0.5),
                $"Верхняя полоса MasterPane должна занимать всю ширину при {width}x{height} @ {scale}");
            Assert.That(Descendants<FrameworkElement>(view).Any(el =>
                    System.Windows.Automation.AutomationProperties.GetAutomationId(el) is "MultistreamSaveButton" or "MultistreamDiscardButton"),
                Is.False,
                "Нижняя панель ручного сохранения/отмены не должна присутствовать в MultistreamPageView");

            foreach (var card in harness.Page.Cards)
            {
                var container = (ListBoxItem)platformCards.ItemContainerGenerator.ContainerFromItem(card);
                Assert.That(container, Is.Not.Null);
                var bounds = container.TransformToAncestor(masterPane).TransformBounds(new(container.RenderSize));
                Assert.That(bounds.Right, Is.LessThanOrEqualTo(masterPane.ViewportWidth + 0.5),
                    $"Карточка {card.Status.DisplayName} обрезана справа при {width}x{height} @ {scale}: Right={bounds.Right:F1}, ViewportWidth={masterPane.ViewportWidth:F1}");
                Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(masterPane.ActualHeight + 0.5),
                    $"Карточка {card.Status.DisplayName} обрезана снизу в MasterPane при {width}x{height} @ {scale}: Bottom={bounds.Bottom:F1}, MasterHeight={masterPane.ActualHeight:F1}");

                var cardBorder = Descendants<Border>(container).First(b => b.Name == "CardBorder");
                var cardInnerRight = cardBorder.ActualWidth - cardBorder.Padding.Right - cardBorder.BorderThickness.Right;

                var titleText = Descendants<TextBlock>(cardBorder).First(t => t.Text == card.Status.DisplayName);
                var titleBounds = titleText.TransformToAncestor(cardBorder).TransformBounds(new(titleText.RenderSize));
                var naturalTitle = MeasureUnconstrainedWidth(titleText);
                Assert.That(titleText.ActualWidth, Is.GreaterThanOrEqualTo(naturalTitle - 1.0),
                    $"Название «{card.Status.DisplayName}» на карточке обрезано при {width}x{height} @ {scale}: Actual={titleText.ActualWidth:F1}, Natural={naturalTitle:F1}");

                foreach (var button in Descendants<Button>(cardBorder).Where(IsEffectivelyVisible))
                {
                    var btnBounds = button.TransformToAncestor(cardBorder).TransformBounds(new(button.RenderSize));
                    Assert.That(btnBounds.Right, Is.LessThanOrEqualTo(cardInnerRight + 0.5),
                        $"Кнопка «{button.Content}» на карточке {card.Status.DisplayName} обрезана справа при {width}x{height} @ {scale}: Right={btnBounds.Right:F1}, InnerRight={cardInnerRight:F1}");
                    Assert.That(titleBounds.Right, Is.LessThanOrEqualTo(btnBounds.Left + 0.5),
                        $"Название «{card.Status.DisplayName}» налезает на кнопку «{button.Content}» при {width}x{height} @ {scale}: TitleRight={titleBounds.Right:F1}, BtnLeft={btnBounds.Left:F1}");
                }

                if (card.Status.HasMultipleChannels)
                {
                    var countText = Descendants<TextBlock>(cardBorder)
                        .First(t => t.Text == card.Status.ChannelCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var countBounds = countText.TransformToAncestor(cardBorder).TransformBounds(new(countText.RenderSize));
                    Assert.That(countBounds.Right, Is.LessThanOrEqualTo(cardInnerRight + 0.5),
                        $"Счётчик каналов на карточке {card.Status.DisplayName} обрезан справа при {width}x{height} @ {scale}: Right={countBounds.Right:F1}, InnerRight={cardInnerRight:F1}");
                }
            }

            var cardsBounds = platformCards.TransformToAncestor(masterPane).TransformBounds(new(platformCards.RenderSize));
            var autoBounds = automationButton.TransformToAncestor(masterPane).TransformBounds(new(automationButton.RenderSize));
            if (view.IsAutomationButtonWrapped)
            {
                Assert.That(cardsBounds.Bottom, Is.LessThanOrEqualTo(autoBounds.Top + 0.5),
                    $"При переносе кнопка «Профили и автоматика» пересекается с карточками при {width}x{height} @ {scale}");
            }
            else
            {
                Assert.That(cardsBounds.Right, Is.LessThanOrEqualTo(autoBounds.Left + 0.5),
                    $"Кнопка «Профили и автоматика» пересекается с карточками при {width}x{height} @ {scale}");
            }
            Assert.That(autoBounds.Right, Is.LessThanOrEqualTo(masterPane.ViewportWidth + 0.5),
                $"Кнопка «Профили и автоматика» обрезана справа при {width}x{height} @ {scale}: Right={autoBounds.Right:F1}, ViewportWidth={masterPane.ViewportWidth:F1}");
            Assert.That(autoBounds.Bottom, Is.LessThanOrEqualTo(masterPane.ActualHeight + 0.5),
                $"Кнопка «Профили и автоматика» обрезана снизу при {width}x{height} @ {scale}: Bottom={autoBounds.Bottom:F1}, MasterHeight={masterPane.ActualHeight:F1}");

            foreach (var card in harness.Page.Cards)
            {
                harness.Page.SelectPlatformCommand.Execute(card);
                ArrangeWithResponsivePass(host, view, new(width, height));

                var stepTabsList = (ListBox)view.FindName("PlatformStepTabsList")!;
                var stepTabsBounds = stepTabsList.TransformToAncestor(detailScroll).TransformBounds(new(stepTabsList.RenderSize));
                Assert.That(stepTabsBounds.Right, Is.LessThanOrEqualTo(detailScroll.ViewportWidth + 0.5),
                    $"Полоса табов шагов на {card.Status.DisplayName} обрезана справа при {width}x{height} @ {scale}: Right={stepTabsBounds.Right:F1}, Viewport={detailScroll.ViewportWidth:F1}");

                harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
                ArrangeWithResponsivePass(host, view, new(width, height));

                var step3Section = Descendants<FrameworkElement>(detailScroll)
                    .First(el => System.Windows.Automation.AutomationProperties.GetAutomationId(el) == "MultistreamStep3Section");
                var step3Bounds = step3Section.TransformToAncestor(detailScroll).TransformBounds(new(step3Section.RenderSize));
                Assert.That(step3Bounds.Right, Is.LessThanOrEqualTo(detailScroll.ViewportWidth + 0.5),
                    $"Вкладка «Каналы» на {card.Status.DisplayName} обрезана справа при {width}x{height} @ {scale}: Right={step3Bounds.Right:F1}, Viewport={detailScroll.ViewportWidth:F1}");

                var catalogView = Descendants<ChannelCatalogSettingsSectionView>(view).Single();
                var channelList = Descendants<ListBox>(catalogView).Single();
                var cardGrid = Descendants<System.Windows.Controls.Primitives.UniformGrid>(channelList).Single();
                var selectedEditor = (ContentControl)catalogView.FindName("SelectedChannelEditor")!;
                Assert.That(cardGrid.Columns, Is.EqualTo(1));
                var listBounds = channelList.TransformToAncestor(catalogView).TransformBounds(new(channelList.RenderSize));
                var editorBounds = selectedEditor.TransformToAncestor(catalogView).TransformBounds(new(selectedEditor.RenderSize));
                if (catalogView.IsTwoColumnCards)
                {
                    Assert.That(listBounds.Right, Is.LessThanOrEqualTo(editorBounds.Left + 0.5),
                        $"При двухколоночной раскладке список каналов и редактор пересекаются при {width}x{height} @ {scale}: ListRight={listBounds.Right:F1}, EditorLeft={editorBounds.Left:F1}");
                }
                else
                {
                    Assert.That(listBounds.Bottom, Is.LessThanOrEqualTo(editorBounds.Top + 0.5),
                        $"При одноколоночной раскладке редактор налезает на список каналов при {width}x{height} @ {scale}: ListBottom={listBounds.Bottom:F1}, EditorTop={editorBounds.Top:F1}");
                }

                var editorInDetail = selectedEditor.TransformToAncestor(detailScroll).TransformBounds(new(selectedEditor.RenderSize));
                Assert.That(editorInDetail.Right, Is.LessThanOrEqualTo(detailScroll.ViewportWidth + 0.5),
                    $"Редактор канала обрезан справа при {width}x{height} @ {scale}: Right={editorInDetail.Right:F1}, Viewport={detailScroll.ViewportWidth:F1}");
                foreach (var roleCombo in Descendants<ComboBox>(selectedEditor).Where(IsEffectivelyVisible))
                {
                    Assert.That(roleCombo.ActualWidth, Is.GreaterThanOrEqualTo(140),
                        $"Список аккаунта роли слишком узкий на {card.Status.DisplayName} при {width}x{height} @ {scale}: Width={roleCombo.ActualWidth:F1}");
                }
                List<double> rowHeights = [];

                foreach (var channel in harness.Editor.VisibleChannels)
                {
                    var row = (ListBoxItem)channelList.ItemContainerGenerator.ContainerFromItem(channel);
                    Assert.That(row, Is.Not.Null);
                    rowHeights.Add(row.ActualHeight);

                    var rowBounds = row.TransformToAncestor(detailScroll).TransformBounds(new(row.RenderSize));
                    Assert.That(rowBounds.Right, Is.LessThanOrEqualTo(detailScroll.ViewportWidth + 0.5),
                        $"Строка канала {channel.DisplayName} обрезана справа при {width}x{height} @ {scale}: Right={rowBounds.Right:F1}, Viewport={detailScroll.ViewportWidth:F1}");

                    var rowBorder = Descendants<Border>(row).First(b => b.Name == "CardBorder");
                    var rowInnerRight = rowBorder.ActualWidth - rowBorder.Padding.Right - rowBorder.BorderThickness.Right;

                    var nameText = Descendants<TextBlock>(rowBorder).First(t => t.Text == channel.DisplayName);
                    var namePanel = (Panel)VisualTreeHelper.GetParent(nameText);
                    var nameBoundsInPanel = nameText.TransformToAncestor(namePanel).TransformBounds(new(nameText.RenderSize));
                    var nameBoundsInRow = nameText.TransformToAncestor(rowBorder).TransformBounds(new(nameText.RenderSize));
                    var naturalWidth = MeasureUnconstrainedWidth(nameText);
                    Assert.That(nameText.ActualWidth, Is.GreaterThanOrEqualTo(naturalWidth - 1.0),
                        $"Имя канала «{channel.DisplayName}» ({card.Status.DisplayName}) сжато при {width}x{height} @ {scale}: Actual={nameText.ActualWidth:F1}, Natural={naturalWidth:F1}");
                    Assert.That(nameBoundsInPanel.Right, Is.LessThanOrEqualTo(namePanel.ActualWidth + 0.5),
                        $"Имя канала «{channel.DisplayName}» ({card.Status.DisplayName}) вылезло за колонку при {width}x{height} @ {scale}: NameRight={nameBoundsInPanel.Right:F1}, PanelWidth={namePanel.ActualWidth:F1}");

                    foreach (var tb in Descendants<TextBlock>(rowBorder).Where(t => IsEffectivelyVisible(t) && t.ActualWidth > 0))
                    {
                        var tbBounds = tb.TransformToAncestor(rowBorder).TransformBounds(new(tb.RenderSize));
                        Assert.That(tbBounds.Right, Is.LessThanOrEqualTo(rowInnerRight + 0.5),
                            $"Текст «{tb.Text}» в строке «{channel.DisplayName}» обрезан справа при {width}x{height} @ {scale}: Right={tbBounds.Right:F1}, InnerRight={rowInnerRight:F1}");
                        if (!ReferenceEquals(tb, nameText) && !ReferenceEquals(VisualTreeHelper.GetParent(tb), namePanel)
                            && !ReferenceEquals(VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(tb)), namePanel)
                            && VerticalRangesOverlap(nameBoundsInRow, tbBounds))
                        {
                            Assert.That(nameBoundsInRow.Right, Is.LessThanOrEqualTo(tbBounds.Left + 0.5),
                                $"Имя «{channel.DisplayName}» налезает на «{tb.Text}» при {width}x{height} @ {scale}: NameRight={nameBoundsInRow.Right:F1}, OtherLeft={tbBounds.Left:F1}");
                        }
                    }

                    foreach (var actionButton in Descendants<Button>(rowBorder).Where(IsEffectivelyVisible))
                    {
                        var btnBounds = actionButton.TransformToAncestor(rowBorder).TransformBounds(new(actionButton.RenderSize));
                        Assert.That(btnBounds.Right, Is.LessThanOrEqualTo(rowInnerRight + 0.5),
                            $"Кнопка в строке канала «{channel.DisplayName}» обрезана справа при {width}x{height} @ {scale}: Right={btnBounds.Right:F1}, InnerRight={rowInnerRight:F1}");
                    }
                }

                if (rowHeights.Count >= 2)
                {
                    Assert.That(rowHeights.Max() - rowHeights.Min(), Is.LessThanOrEqualTo(0.5),
                        $"Разная высота строк каналов на {card.Status.DisplayName} при {width}x{height} @ {scale}: [{string.Join(", ", rowHeights.Select(h => $"{h:F1}"))}]");
                }

                var addInput = Descendants<TextBox>(catalogView)
                    .Single(t => System.Windows.Automation.AutomationProperties.GetName(t) == "Логин, ID или ссылка на канал");
                Assert.That(addInput.ActualWidth, Is.GreaterThanOrEqualTo(140),
                    $"Поле добавления канала слишком узкое на {card.Status.DisplayName} при {width}x{height} @ {scale}: Width={addInput.ActualWidth:F1}");
            }
        });
    }

    [TestCase("Light", 764, 540, StreamingPlatform.Twitch)]
    [TestCase("Dark", 1390, 840, StreamingPlatform.YouTube)]
    public async Task Multistream_channel_cards_keep_live_offline_and_unavailable_states_distinct(
        string theme, int width, int height, StreamingPlatform platform)
    {
        var active = platform == StreamingPlatform.Twitch ? "90020006" : "UC_MAIN";
        var other = platform == StreamingPlatform.Twitch ? "77001122" : "UC_ARCH";
        var monitor = new CardMonitor(platform);
        monitor.Set(active, StreamStatus.Offline);
        monitor.Set(other, StreamStatus.Online, new() { Title = "Вечерний стрим", ViewerCount = 42 });
        await using var harness = CreateHarness(monitor);
        harness.Page.OpenPlatform(platform);
        harness.Page.Status.SetPageOnScreen(true);

        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = new Border { Child = HostWithMainWindowFont(view) };
        host.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new($"pack://application:,,,/KeepShell;component/Resources/Themes/{theme}.xaml"),
        });
        host.SetResourceReference(Border.BackgroundProperty, "Bg.Base");
        var viewport = new Size(width, height);
        ArrangeWithResponsivePass(host, view, viewport);

        var catalog = Descendants<ChannelCatalogSettingsSectionView>(view).Single();
        var cards = Descendants<ListBox>(catalog).Single();
        var activeCard = harness.Editor.VisibleChannels.Single(c => c.ChannelId == active);
        var otherCard = harness.Editor.VisibleChannels.Single(c => c.ChannelId == other);
        var otherItem = (ListBoxItem)cards.ItemContainerGenerator.ContainerFromItem(otherCard);
        Assert.Multiple(() =>
        {
            Assert.That(activeCard.RuntimeStatus.BroadcastText, Is.EqualTo("Не в эфире"));
            Assert.That(otherCard.RuntimeStatus.BroadcastText, Is.EqualTo("В эфире · 42 зр."));
            Assert.That(otherCard.RuntimeStatus.BroadcastDetails, Is.EqualTo("Вечерний стрим"));
            Assert.That(otherCard.RuntimeStatus.ChatText, Is.EqualTo("Чат: не подключён"));
            Assert.That(Descendants<TextBlock>(otherItem).Any(t => t.Text == otherCard.RuntimeStatus.BroadcastText), Is.True);
        });
        TestResources.CaptureAccountLayout(host, $"channels-{theme}", width, height);

        cards.SelectedItem = otherCard;
        Assert.That(harness.Editor.SelectedChannel, Is.SameAs(otherCard));
        Assert.That(activeCard.IsActive, Is.True);
        Assert.That(harness.Page.HasUnsavedChanges, Is.False);

        monitor.Set(other, StreamStatus.Online, availability: ChannelMonitoringAvailability.Unavailable);
        var statusTimer = harness.Dispatcher.Timers.Single(timer => timer.Interval == TimeSpan.FromSeconds(1));
        statusTimer.Tick();
        ArrangeWithResponsivePass(host, view, viewport);

        Assert.Multiple(() =>
        {
            Assert.That(activeCard.RuntimeStatus.BroadcastText, Is.EqualTo("Не в эфире"));
            Assert.That(otherCard.RuntimeStatus.BroadcastText, Is.EqualTo("Статус эфира неизвестен"));
            Assert.That(otherCard.RuntimeStatus.BroadcastSeverity, Is.Not.EqualTo(StatusSeverity.Success));
            Assert.That(otherCard.RuntimeStatus.BroadcastDetails, Is.EqualTo("мониторинг недоступен"));
            Assert.That(Descendants<TextBlock>(otherItem).Any(t => t.Text == otherCard.RuntimeStatus.BroadcastText), Is.True);
            Assert.That(cards.SelectedItem, Is.SameAs(otherCard));
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
        });
        TestResources.CaptureAccountLayout(host, $"channels-{theme}-unavailable", width, height);

        monitor.Set(other, StreamStatus.Offline);
        statusTimer.Tick();
        Assert.That(otherCard.RuntimeStatus.BroadcastText, Is.EqualTo("Не в эфире"));
    }

    [TestCase("Light", 764, 540)]
    [TestCase("Dark", 1190, 820)]
    public async Task Multistream_accounts_show_compact_permission_summaries_until_expanded(string theme, int width, int height)
    {
        ApplyScale(1.0);
        await using var harness = CreateHarness();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Accounts);
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        host.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new($"pack://application:,,,/KeepShell;component/Resources/Themes/{theme}.xaml"),
        });
        host.SetResourceReference(Control.BackgroundProperty, "Bg.Base");
        var viewport = new Size(width, height);
        ArrangeWithResponsivePass(host, view, viewport);
        var accounts = (ContentControl)view.FindName("PlatformAccountsHost")!;
        var cards = Descendants<System.Windows.Controls.Primitives.UniformGrid>(accounts).Single();
        Assert.That(cards.Columns, Is.EqualTo(width >= 1000 ? 2 : 1));
        var grant = harness.Page.Accounts!.Accounts[0].Grants[0];
        var summary = Descendants<Button>(accounts).First(b => Equals(b.Content, grant.PermissionsLabel));
        Assert.That(IsEffectivelyVisible(summary), Is.True);
        Assert.That(grant.IsPermissionsExpanded, Is.False);
        TestResources.CaptureAccountLayout(host, $"accounts-{theme}-compact", width, height);

        grant.TogglePermissionsCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.That(Descendants<TextBlock>(accounts).Any(t => IsEffectivelyVisible(t) && t.Text == grant.Permissions[0].Name), Is.True);
        TestResources.CaptureAccountLayout(host, $"accounts-{theme}-details", width, height);
    }

    [TestCase(1660, 980, Description = "wide")]
    [TestCase(840, 620, Description = "compact")]
    public async Task Multistream_switching_platforms_tabs_and_active_channel_does_not_jump_layout(double width, double height)
    {
        ApplyScale(1.0);
        await using var harness = CreateHarness();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        Size viewport = new(width, height);
        ArrangeWithResponsivePass(host, view, viewport);

        var detailScroll = (ScrollViewer)view.FindName("DetailScroll")!;
        var channelEditor = (ContentControl)view.FindName("ChannelEditor")!;
        var platformSettingsHost = (ItemsControl)view.FindName("PlatformSettingsHost")!;
        var automationSection = (FrameworkElement)view.FindName("AutomationSection")!;
        var stepTabsList = (ListBox)view.FindName("PlatformStepTabsList")!;
        var step3Section = Descendants<FrameworkElement>(detailScroll)
            .First(el => System.Windows.Automation.AutomationProperties.GetAutomationId(el) == "MultistreamStep3Section");

        var baseDetailWidth = channelEditor.ActualWidth;
        var baseStep3Visible = IsEffectivelyVisible(step3Section);

        var catalogView = Descendants<ChannelCatalogSettingsSectionView>(view).Single();
        var channelList = Descendants<ListBox>(catalogView).Single();
        var row0 = (ListBoxItem)channelList.ItemContainerGenerator.ContainerFromIndex(0);
        var row1 = (ListBoxItem)channelList.ItemContainerGenerator.ContainerFromIndex(1);
        var row0HeightBefore = row0.ActualHeight;
        var row1HeightBefore = row1.ActualHeight;
        Assert.That(row0HeightBefore, Is.EqualTo(row1HeightBefore).Within(0.5),
            $"Разная высота активной ({row1HeightBefore:F1}) и неактивной ({row0HeightBefore:F1}) строк канала при {width}x{height}");

        await harness.Editor.VisibleChannels[0].MakeActiveCommand.ExecuteAsync(null);
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.Multiple(() =>
        {
            Assert.That(row0.ActualHeight, Is.EqualTo(row0HeightBefore).Within(0.5), "Высота строки 0 прыгнула после «Сделать активным»");
            Assert.That(row1.ActualHeight, Is.EqualTo(row1HeightBefore).Within(0.5), "Высота строки 1 прыгнула после «Сделать активным»");
            Assert.That(channelEditor.ActualWidth, Is.EqualTo(baseDetailWidth).Within(0.5), "Ширина рабочей области прыгнула при появлении нижней панели сохранения");
        });

        harness.Page.DiscardUnsavedChangesCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);

        harness.Page.SelectPlatformCommand.Execute(harness.Page.Cards[1]);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        ArrangeWithResponsivePass(host, view, viewport);
        var ytDetailWidth = channelEditor.ActualWidth;

        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Accounts);
        ArrangeWithResponsivePass(host, view, viewport);
        var accountsHost = (ContentControl)view.FindName("PlatformAccountsHost")!;
        var ytAccountsWidth = accountsHost.ActualWidth;

        harness.Page.Accounts!.ToggleTechnicalModeCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);
        var ytAccountsTechWidth = accountsHost.ActualWidth;
        harness.Page.Accounts.ToggleTechnicalModeCommand.Execute(null);

        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        ArrangeWithResponsivePass(host, view, viewport);
        var ytParamsWidth = platformSettingsHost.ActualWidth;
        var stepTabsY = stepTabsList.TransformToAncestor(view).Transform(default).Y;

        harness.Page.OpenAutomationCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);
        var autoWidth = automationSection.ActualWidth;
        var profilesTab = Descendants<ListBoxItem>(view).First(item => System.Windows.Automation.AutomationProperties.GetAutomationId(item) == "MultistreamAutoTabProfiles");
        var autoTabsY = profilesTab.TransformToAncestor(view).Transform(default).Y;

        Assert.Multiple(() =>
        {
            Assert.That(baseStep3Visible, Is.True, "Вкладка «Каналы» должна оставаться видимой на экране");
            Assert.That(stepTabsY, Is.GreaterThanOrEqualTo(0), $"Вкладки шагов вышли за верх экрана ({width}x{height}): {stepTabsY:F1}");
            Assert.That(autoTabsY, Is.GreaterThanOrEqualTo(0), $"Вкладки в «Профили и автоматика» вышли за верх экрана ({width}x{height}): {autoTabsY:F1}");
            Assert.That(ytDetailWidth, Is.EqualTo(baseDetailWidth).Within(0.5), $"Ширина прыгнула при смене площадки ({width}x{height}): {ytDetailWidth:F1} vs {baseDetailWidth:F1}");
            Assert.That(ytAccountsWidth, Is.EqualTo(baseDetailWidth).Within(0.5), $"Ширина прыгнула на блоке аккаунтов ({width}x{height}): {ytAccountsWidth:F1} vs {baseDetailWidth:F1}");
            Assert.That(ytAccountsTechWidth, Is.EqualTo(baseDetailWidth).Within(0.5), $"Ширина прыгнула в техническом виде аккаунтов ({width}x{height}): {ytAccountsTechWidth:F1} vs {baseDetailWidth:F1}");
            Assert.That(ytParamsWidth, Is.EqualTo(baseDetailWidth).Within(0.5), $"Ширина прыгнула на длинном блоке параметров ({width}x{height}): {ytParamsWidth:F1} vs {baseDetailWidth:F1}");
            Assert.That(autoWidth, Is.EqualTo(baseDetailWidth).Within(0.5), $"Ширина прыгнула в «Профили и автоматика» ({width}x{height}): {autoWidth:F1} vs {baseDetailWidth:F1}");
            Assert.That(detailScroll.VerticalOffset, Is.EqualTo(0).Within(0.5), "Открытие «Профили и автоматика» не должно прокручивать заголовок за верх экрана");
        });
    }

    [Test]
    public async Task Multistream_automation_tabs_sync_segmented_listbox_selection_and_automation_ids()
    {
        ApplyScale(1.0);
        await using var harness = CreateHarness();
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        Size viewport = new(1180, 620);

        ArrangeWithResponsivePass(host, view, viewport);
        var automationSection = (GroupBox)view.FindName("AutomationSection")!;
        Assert.That(VisualTreeHelper.GetChildrenCount(automationSection), Is.Zero);

        harness.Page.OpenAutomationCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);

        var tabsList = (ListBox)automationSection.Template.FindName("AutomationTabsList", automationSection);
        var items = Descendants<ListBoxItem>(tabsList).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(items, Has.Count.EqualTo(3));
            Assert.That(items.Select(System.Windows.Automation.AutomationProperties.GetAutomationId),
                Is.EqualTo(new[] { "MultistreamAutoTabProfiles", "MultistreamAutoTabAutomation", "MultistreamAutoTabGroups" }));
            Assert.That(items.Select(System.Windows.Automation.AutomationProperties.GetName),
                Is.EqualTo(new[] { "Профили трансляции", "Автоматика", "Группы каналов" }));
            Assert.That(tabsList.SelectedValue, Is.EqualTo(MultistreamAutomationTab.Profiles));
        });

        items[1].IsSelected = true;
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.Multiple(() =>
        {
            Assert.That(harness.Page.SelectedAutomationTab, Is.EqualTo(MultistreamAutomationTab.Automation));
            Assert.That(harness.Page.IsAutomationTabSelected, Is.True);
        });

        harness.Page.SelectAutomationTabCommand.Execute(MultistreamAutomationTab.Groups);
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.Multiple(() =>
        {
            Assert.That(tabsList.SelectedValue, Is.EqualTo(MultistreamAutomationTab.Groups));
            Assert.That(items[2].IsSelected, Is.True);
        });

        harness.Page.SelectPlatformCommand.Execute(harness.Page.Cards[0]);
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.That(automationSection.Visibility, Is.EqualTo(Visibility.Collapsed));

        harness.Page.OpenAutomationCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.That(automationSection.Template.FindName("AutomationTabsList", automationSection), Is.SameAs(tabsList));
    }

    [Test]
    public async Task Multistream_platform_step_tabs_sync_segmented_listbox_selection_indicators_and_scroll_reset()
    {
        ApplyScale(1.0);
        await using var harness = CreateHarness();
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        Size viewport = new(1180, 620);
        ArrangeWithResponsivePass(host, view, viewport);

        var detailScroll = (ScrollViewer)view.FindName("DetailScroll")!;
        var tabsList = (ListBox)view.FindName("PlatformStepTabsList")!;
        var items = Descendants<ListBoxItem>(tabsList).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(items, Has.Count.EqualTo(4));
            Assert.That(items.Select(System.Windows.Automation.AutomationProperties.GetAutomationId),
                Is.EqualTo(new[] { "MultistreamStepTabAccess", "MultistreamStepTabAccounts", "MultistreamStepTabChannels", "MultistreamStepTabSettings" }));
            Assert.That(items.Select(System.Windows.Automation.AutomationProperties.GetName),
                Is.EqualTo(new[] { "1. Доступ", "2. Аккаунты", "3. Каналы, каналов: 2, настроено", "4. Настройки" }));
            Assert.That(tabsList.SelectedValue, Is.EqualTo(MultistreamPlatformStep.Access));
        });

        detailScroll.ScrollToVerticalOffset(80);
        items[1].IsSelected = true;
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.Multiple(() =>
        {
            Assert.That(harness.Page.SelectedPlatformStep, Is.EqualTo(MultistreamPlatformStep.Accounts));
            Assert.That(harness.Page.IsAccountsTabSelected, Is.True);
            Assert.That(detailScroll.VerticalOffset, Is.EqualTo(0).Within(0.5), "Переключение таба должно возвращать прокрутку к верху");
        });

        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        ArrangeWithResponsivePass(host, view, viewport);
        Assert.Multiple(() =>
        {
            Assert.That(tabsList.SelectedValue, Is.EqualTo(MultistreamPlatformStep.Channels));
            Assert.That(items[2].IsSelected, Is.True);
        });
    }

    [Test]
    public async Task Switching_from_three_step_platform_on_channels_to_one_step_platform_keeps_segmented_selection()
    {
        ApplyScale(1.0);
        await using var harness = CreateHarness(includeVkLive: true);
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        Size viewport = new(1180, 620);

        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        ArrangeWithResponsivePass(host, view, viewport);

        var vkCard = harness.Page.Cards.Single(c => c.Status.Platform == StreamingPlatform.VkLive);
        harness.Page.SelectPlatformCommand.Execute(vkCard);
        ArrangeWithResponsivePass(host, view, viewport);

        var tabsList = (ListBox)view.FindName("PlatformStepTabsList")!;
        var items = Descendants<ListBoxItem>(tabsList).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Page.SelectedPlatformStep, Is.EqualTo(MultistreamPlatformStep.Channels));
            Assert.That(tabsList.SelectedValue, Is.EqualTo(MultistreamPlatformStep.Channels));
            Assert.That(tabsList.SelectedItem, Is.Not.Null);
            Assert.That(items, Has.Count.EqualTo(1));
            Assert.That(items[0].IsSelected, Is.True);
        });
    }

    [Test]
    public async Task Multistream_reveal_section_for_channels_parameters_and_automation_keeps_header_visible()
    {
        ApplyScale(1.0);
        await using var harness = CreateHarness();
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        Size viewport = new(1180, 620);
        ArrangeWithResponsivePass(host, view, viewport);

        var detailScroll = (ScrollViewer)view.FindName("DetailScroll")!;

        harness.Page.OpenPlatform(StreamingPlatform.Twitch);
        ArrangeWithResponsivePass(host, view, viewport);
        view.ApplySectionRevealForTest(harness.Page);
        var channelsOffset = detailScroll.VerticalOffset;

        harness.Page.OpenSelectedPlatformParametersCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);
        view.ApplySectionRevealForTest(harness.Page);
        var paramsOffset = detailScroll.VerticalOffset;

        harness.Page.OpenAutomationCommand.Execute(null);
        ArrangeWithResponsivePass(host, view, viewport);
        view.ApplySectionRevealForTest(harness.Page);
        var autoOffset = detailScroll.VerticalOffset;

        Assert.Multiple(() =>
        {
            Assert.That(channelsOffset, Is.EqualTo(0).Within(0.5), $"OpenPlatform(Twitch) прокрутил шапку за верх: VerticalOffset={channelsOffset:F1}");
            Assert.That(paramsOffset, Is.EqualTo(0).Within(0.5), $"OpenSelectedPlatformParameters прокрутил шапку за верх: VerticalOffset={paramsOffset:F1}");
            Assert.That(autoOffset, Is.EqualTo(0).Within(0.5), $"OpenAutomation прокрутил шапку за верх: VerticalOffset={autoOffset:F1}");
        });
    }

    [TestCase(1660, 980, 1.0, Description = "wide 1.0")]
    [TestCase(1660, 980, 1.6, Description = "wide 1.6")]
    public async Task Multistream_long_channel_name_and_connecting_label_do_not_clip_platform_card(double width, double height, double scale)
    {
        ApplyScale(scale);
        await using var harness = CreateHarness();
        harness.Page.SelectPlatformCommand.Execute(harness.Page.Cards[1]);
        harness.Page.Cards[1].Status.ChannelName = "@VeryLongYouTubeChannelHandleForTestingClipping";
        harness.Page.Cards[1].Status.ConnectionActionLabel = "Отменить подключение";

        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        ArrangeWithResponsivePass(host, view, new(width, height));

        var platformCards = (ListBox)view.FindName("PlatformCards")!;
        var detailScroll = (ScrollViewer)view.FindName("DetailScroll")!;
        var container = (ListBoxItem)platformCards.ItemContainerGenerator.ContainerFromItem(harness.Page.Cards[1]);
        var cardBorder = Descendants<Border>(container).First(b => b.Name == "CardBorder");
        var cardInnerRight = cardBorder.ActualWidth - cardBorder.Padding.Right - cardBorder.BorderThickness.Right;

        var titleText = Descendants<TextBlock>(cardBorder).First(t => t.Text == "YouTube");
        var naturalTitle = MeasureUnconstrainedWidth(titleText);
        var countText = Descendants<TextBlock>(cardBorder)
            .First(t => t.Text == harness.Page.Cards[1].Status.ChannelCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var countBounds = countText.TransformToAncestor(cardBorder).TransformBounds(new(countText.RenderSize));
        var connectBtn = Descendants<Button>(detailScroll)
            .Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "MultistreamConnectYouTube" && IsEffectivelyVisible(b));
        var btnBounds = connectBtn.TransformToAncestor(detailScroll).TransformBounds(new(connectBtn.RenderSize));

        Assert.Multiple(() =>
        {
            Assert.That(Descendants<Button>(cardBorder).Where(IsEffectivelyVisible), Is.Empty,
                $"Карточка площадки YouTube не должна содержать вложенных кнопок подключения (@ {scale})");
            Assert.That(titleText.ActualWidth, Is.GreaterThanOrEqualTo(naturalTitle - 1.0),
                $"Название «YouTube» сжато при длинном имени канала (@ {scale}): Actual={titleText.ActualWidth:F1}, Natural={naturalTitle:F1}");
            Assert.That(countBounds.Right, Is.LessThanOrEqualTo(cardInnerRight + 0.5),
                $"Счётчик каналов вылез за карточку при длинном имени канала (@ {scale}): Right={countBounds.Right:F1}, InnerRight={cardInnerRight:F1}");
            Assert.That(btnBounds.Right, Is.LessThanOrEqualTo(detailScroll.ViewportWidth + 0.5),
                $"Кнопка «Отменить подключение» в заголовке площадки обрезана (@ {scale}): Right={btnBounds.Right:F1}, Viewport={detailScroll.ViewportWidth:F1}");
        });
    }

    [TestCase(764, 540, 1.0, Description = "compact 1.0")]
    [TestCase(1020, 700, 1.6, Description = "1280x800 scale 1.6")]
    public async Task Dependency_warning_banners_wrap_within_container_width_on_narrow_columns(
        double width, double height, double scale)
    {
        ApplyScale(scale);
        await using var harness = CreateHarness();
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        ArrangeWithResponsivePass(host, view, new(width, height));

        var detailScroll = (ScrollViewer)view.FindName("DetailScroll")!;
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Accounts);
        ArrangeWithResponsivePass(host, view, new(width, height));
        var step2Banner = Descendants<Border>(detailScroll)
            .First(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "PlatformAccountsStep1DependencyBanner");
        AssertBannerTextFitsInsideContainer(step2Banner, detailScroll, "Шаг 2", "PlatformAccountsStep1DependencyText", width, height, scale);

        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        ArrangeWithResponsivePass(host, view, new(width, height));
        var step3Banner = Descendants<Border>(detailScroll)
            .First(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "ChannelCatalogStepDependencyBanner");
        AssertBannerTextFitsInsideContainer(step3Banner, detailScroll, "Шаг 3", "ChannelCatalogStepDependencyText", width, height, scale);
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task Channel_text_fields_commit_on_lost_focus_instead_of_every_keystroke()
    {
        await using var harness = CreateHarness();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        var view = new MultistreamPageView { DataContext = harness.Page };
        var host = HostWithMainWindowFont(view);
        ArrangeWithResponsivePass(host, view, new(1180, 760));

        var catalogView = Descendants<ChannelCatalogSettingsSectionView>(view).Single();
        var nameBox = Descendants<TextBox>(catalogView)
            .Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Название канала");
        var obsCombo = Descendants<ComboBox>(catalogView)
            .Single(combo => System.Windows.Automation.AutomationProperties.GetName(combo) == "Выход OBS");

        var editedCount = 0;
        harness.Editor.Edited += (_, _) => editedCount++;

        var nameBinding = System.Windows.Data.BindingOperations.GetBinding(nameBox, TextBox.TextProperty);
        var obsBinding = System.Windows.Data.BindingOperations.GetBinding(obsCombo, ComboBox.TextProperty);
        Assert.Multiple(() =>
        {
            Assert.That(nameBinding?.UpdateSourceTrigger, Is.EqualTo(System.Windows.Data.UpdateSourceTrigger.LostFocus));
            Assert.That(obsBinding?.UpdateSourceTrigger, Is.EqualTo(System.Windows.Data.UpdateSourceTrigger.LostFocus));
        });

        nameBox.Text = "Новое имя";
        obsCombo.Text = "YouTube Alt";
        Assert.That(editedCount, Is.Zero, "Ввод символов не должен сохранять каталог до потери фокуса.");

        System.Windows.Data.BindingOperations.GetBindingExpression(nameBox, TextBox.TextProperty)!.UpdateSource();
        System.Windows.Data.BindingOperations.GetBindingExpression(obsCombo, ComboBox.TextProperty)!.UpdateSource();
        Assert.Multiple(() =>
        {
            Assert.That(harness.Editor.HasPendingEdits, Is.True);
            Assert.That(harness.Editor.SelectedChannel?.DisplayName, Is.EqualTo("Новое имя"));
            Assert.That(harness.Editor.SelectedChannel?.ObsOutputName, Is.EqualTo("YouTube Alt"));
        });

        harness.Editor.FlushPendingEdits();
        Assert.Multiple(() =>
        {
            Assert.That(editedCount, Is.EqualTo(1));
            Assert.That(harness.Editor.HasPendingEdits, Is.False);
        });
    }

    private static void AssertBannerTextFitsInsideContainer(
        Border banner,
        ScrollViewer detailScroll,
        string stepName,
        string textAutomationId,
        double width,
        double height,
        double scale)
    {
        Assert.That(IsEffectivelyVisible(banner), Is.True, $"Баннер зависимости {stepName} должен быть виден");
        var warningText = Descendants<TextBlock>(banner)
            .Single(t => IsEffectivelyVisible(t) && System.Windows.Automation.AutomationProperties.GetAutomationId(t) == textAutomationId);
        var bannerInnerRight = banner.ActualWidth - banner.Padding.Right - banner.BorderThickness.Right;
        var textBoundsInBanner = warningText.TransformToAncestor(banner).TransformBounds(new(warningText.RenderSize));
        var textBoundsInScroll = warningText.TransformToAncestor(detailScroll).TransformBounds(new(warningText.RenderSize));

        Assert.That(textBoundsInBanner.Right, Is.LessThanOrEqualTo(bannerInnerRight + 0.5),
            $"Текст предупреждения {stepName} вылез за баннер при {width}x{height} @ {scale}: Right={textBoundsInBanner.Right:F1}, InnerRight={bannerInnerRight:F1}");
        Assert.That(textBoundsInScroll.Right, Is.LessThanOrEqualTo(detailScroll.ViewportWidth + 0.5),
            $"Текст предупреждения {stepName} обрезан справа при {width}x{height} @ {scale}: Right={textBoundsInScroll.Right:F1}, Viewport={detailScroll.ViewportWidth:F1}");

        foreach (var button in Descendants<Button>(banner).Where(IsEffectivelyVisible))
        {
            var btnBoundsInBanner = button.TransformToAncestor(banner).TransformBounds(new(button.RenderSize));
            Assert.That(btnBoundsInBanner.Right, Is.LessThanOrEqualTo(bannerInnerRight + 0.5),
                $"Кнопка «{button.Content}» баннера {stepName} вылезла за баннер при {width}x{height} @ {scale}: Right={btnBoundsInBanner.Right:F1}, InnerRight={bannerInnerRight:F1}");
        }
    }

    private LayoutHarness CreateHarness(params IPlatformChannelMonitor[] monitors) =>
        CreateHarness(includeVkLive: false, monitors);

    private LayoutHarness CreateHarness(bool includeVkLive, params IPlatformChannelMonitor[] monitors)
    {
        var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
        var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube");
        IChatPlatform[] platforms = includeVkLive
            ? [twitch, youtube, new StubPlatform(StreamingPlatform.VkLive, "VK Видео Live")]
            : [twitch, youtube];
        var registry = new ChatPlatformRegistry(platforms);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_directory, "channels.json"));
        var accounts = new AccountsStore(filePath: Path.Combine(_directory, "accounts.json"));
        var ytSettingsStore = new YouTubeSettingsStore(filePath: Path.Combine(_directory, "youtube.json"));
        var ytAccountsStore = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "youtube-accounts.json"));
        var manager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory, "settings.json"));
        var server = new KestrelHttpServer(null!, manager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var dispatcher = new ManualUiDispatcher();
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();

        accounts.SaveAll(
            new TwitchAccountSettings { Login = "alex_ci_cd", UserId = "1001", AccessToken = "tok", RefreshToken = "ref", AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30) },
            new TwitchAccountSettings { Login = "thevsakeeper", UserId = "2002", AccessToken = "tok", RefreshToken = "ref", AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
        ytSettingsStore.Save(new() { Enabled = true, ClientId = "yt-client" });
        ytAccountsStore.SaveAll(
            "yt-secret",
            new YouTubeAccountSettings { ChannelId = "UC_BOT", ChannelTitle = "alex_yt", AccessToken = "tok", RefreshToken = "ref", AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30) },
            new YouTubeAccountSettings { ChannelId = "UC_MAIN", ChannelTitle = "VissGames", AccessToken = "tok", RefreshToken = "ref", AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
        catalog.Save(new()
        {
            Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "77001122", DisplayName = "thevsakeeper", IsConfigured = true, MonitoringEnabled = false, BotAccountId = "1001", BotContextId = "default", BotVerifiedSubjectId = "1001", BroadcasterAccountId = "2002", BroadcasterContextId = "default", BroadcasterVerifiedSubjectId = "2002" },
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "90020006", DisplayName = "tsm_viss", IsConfigured = true, MonitoringEnabled = true, BotAccountId = "1001", BotContextId = "default", BotVerifiedSubjectId = "1001" },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_MAIN", DisplayName = "@VissGames", IsConfigured = true, MonitoringEnabled = true, BotAccountId = "UC_BOT", BotContextId = "default", BotVerifiedSubjectId = "UC_BOT", BroadcasterAccountId = "UC_MAIN", BroadcasterContextId = "default", BroadcasterVerifiedSubjectId = "UC_MAIN" },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_ARCH", DisplayName = "@VissGamesArchive", IsConfigured = true, MonitoringEnabled = true, BotAccountId = "UC_BOT", BotContextId = "default", BotVerifiedSubjectId = "UC_BOT" },
            ],
            Platforms =
            [
                new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = "90020006", SwitchMode = ChannelSwitchMode.Manual },
                new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_MAIN", SwitchMode = ChannelSwitchMode.PreselectedNext, PreselectedNextChannelId = "UC_ARCH" },
            ],
        });

        var oauth = new OAuthSettingsViewModel(
            DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
            accounts, dialogs, DispatchProxy.Create<IShellLauncher, InertProxy>(),
            DispatchProxy.Create<IEmbeddedTwitchAuthDialog, InertProxy>(),
            dispatcher, TimeProvider.System, NullLoggerFactory.Instance);
        var ytVm = new YouTubeSettingsSectionViewModel(
            DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
            DispatchProxy.Create<IShellLauncher, InertProxy>(),
            dialogs, dispatcher, TimeProvider.System, NullLoggerFactory.Instance);
        var editor = new ChannelCatalogSettingsSectionViewModel(
            catalog,
            [new FakeAdapter(StreamingPlatform.Twitch, () => accounts.ListAccounts()), new FakeAdapter(StreamingPlatform.YouTube, () => ytAccountsStore.ListAccounts())],
            accounts, ytAccountsStore,
            shellLauncher: DispatchProxy.Create<IShellLauncher, InertProxy>(),
            twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
            youtubeOAuth: DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
            settingsManager: manager,
            youtubeSettingsStore: ytSettingsStore,
            platformRegistry: registry);
        var groups = new ChannelGroupsSettingsSectionViewModel(catalog, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance));
        var profilesSection = new BroadcastProfilesSettingsSectionViewModel(null!);

        var settings = new SettingsPageViewModel(
            [
                new BasicSettingsSectionContributor(new(), new(), new(), manager, new StubTargetChannelProvider()),
                new TwitchConnectionSettingsContributor(oauth, accounts, manager, NullLogger<TwitchConnectionSettingsContributor>.Instance),
                new YouTubeConnectionSettingsContributor(ytVm, ytSettingsStore, ytAccountsStore),
                new StreamSettingsSectionContributor(
                    new(),
                    new(new ChatPlatformRegistry([twitch, youtube])),
                    new(new(filePath: Path.Combine(_directory, "polls.json")), TimeProvider.System),
                    new(manager, filePath: Path.Combine(_directory, "platform-lifecycle.json"))),
                new ChannelsSettingsSectionContributor(editor, groups, catalog),
            ],
            manager, server, bus, NullLogger<SettingsPageViewModel>.Instance, dialogs, new MemorySettings(),
            broadcastProfiles: profilesSection, platformRegistry: registry);

        var connection = new BotConnectionManager(new AppHost([], NullLogger<AppHost>.Instance), [], null, bus, NullLogger<BotConnectionManager>.Instance);
        var status = new MultistreamTileViewModel(registry, catalog, connection, new PlatformAuthRegistry([]), monitors, bus, dispatcher, ytSettingsStore);
        var ytControls = new YouTubeMultistreamPlatformControls(settings);
        var platformAccounts = new PlatformAccountsSectionViewModel(
            catalog,
            accounts,
            ytAccountsStore,
            twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
            youtubeOAuth: DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
            settingsManager: manager,
            youtubeSettingsStore: ytSettingsStore,
            shellLauncher: DispatchProxy.Create<IShellLauncher, InertProxy>(),
            dialogService: dialogs,
            eventBus: bus,
            platformRegistry: registry);
        var page = new MultistreamPageViewModel(settings, status, [ytControls], platformAccounts);
        page.OnEnter();

        return new(page, editor, settings, status, connection, dispatcher);
    }

    private static void ArrangeWithResponsivePass(FrameworkElement host, MultistreamPageView view, Size size)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            host.Measure(size);
            host.Arrange(new(size));
            host.UpdateLayout();
            view.UpdateTopStripLayout();
            foreach (var catalog in Descendants<ChannelCatalogSettingsSectionView>(view))
            {
                catalog.UpdateResponsiveLayout();
            }
        }
        host.Measure(size);
        host.Arrange(new(size));
        host.UpdateLayout();
    }

    private static double MeasureUnconstrainedWidth(TextBlock text)
    {
        var probe = new TextBlock
        {
            Text = text.Text,
            FontFamily = text.FontFamily,
            FontSize = text.FontSize,
            FontWeight = text.FontWeight,
            FontStyle = text.FontStyle,
        };
        probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static void ApplyScale(double scale)
    {
        if (Application.Current is null)
        {
            return;
        }

        FontScaleManager.Apply(scale);
        var tokens = new ResourceDictionary { Source = new(Dictionaries[1]) };
        var resources = Application.Current.Resources;
        foreach (var key in tokens.Keys.OfType<string>().Where(static k => k.StartsWith("Font.Size.", StringComparison.Ordinal)))
        {
            resources[key] = Math.Abs(scale - FontScaleManager.DefaultScale) < 0.001
                ? (double)tokens[key]
                : (double)tokens[key] * scale;
        }
        AppScaledSizes.Register(Application.Current);
    }

    private static ContentControl HostWithMainWindowFont(FrameworkElement content)
    {
        var host = new ContentControl { Content = content };
        ViewLocator.InstallInto(host.Resources);
        if (Application.Current?.TryFindResource("Font.Sans") is FontFamily fontFamily)
        {
            host.FontFamily = fontFamily;
        }
        if (Application.Current?.TryFindResource("Font.Size.M") is double fontSize)
        {
            host.FontSize = fontSize;
        }
        return host;
    }

    private static bool IsEffectivelyVisible(UIElement element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
        }

        return true;
    }

    private static bool VerticalRangesOverlap(Rect a, Rect b) =>
        a.Top < b.Bottom - 0.5 && b.Top < a.Bottom - 0.5;

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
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

    private sealed class LayoutHarness(
        MultistreamPageViewModel page,
        ChannelCatalogSettingsSectionViewModel editor,
        SettingsPageViewModel settings,
        MultistreamTileViewModel status,
        BotConnectionManager connection,
        ManualUiDispatcher dispatcher) : IAsyncDisposable
    {
        public MultistreamPageViewModel Page { get; } = page;
        public ChannelCatalogSettingsSectionViewModel Editor { get; } = editor;
        public ManualUiDispatcher Dispatcher { get; } = dispatcher;

        public async ValueTask DisposeAsync()
        {
            status.Dispose();
            settings.Dispose();
            await connection.DisposeAsync();
        }
    }

    private sealed class CardMonitor(StreamingPlatform platform) : IPlatformChannelMonitor
    {
        private readonly Dictionary<ChannelKey, ChannelMonitoringSnapshot> _snapshots = [];

        public StreamingPlatform Platform => platform;
        public string Name => "Мониторинг";
        public int StartOrder => 0;
        public Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(IProgress<string> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RefreshAsync(ChannelKey? channel = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ChannelMonitoringSnapshot GetSnapshot(ChannelKey channel) => _snapshots[channel];
        public IReadOnlyList<ChannelMonitoringSnapshot> GetSnapshots() => [.. _snapshots.Values];

        public void Set(string id, StreamStatus status, StreamInfo? stream = null,
            ChannelMonitoringAvailability availability = ChannelMonitoringAvailability.Active)
        {
            var key = new ChannelKey(platform, id);
            var reason = availability == ChannelMonitoringAvailability.Unavailable
                ? MonitoringUnavailableReason.TransportDisconnected : MonitoringUnavailableReason.None;
            _snapshots[key] = new(key, id, availability, reason, null, status, stream, null, false);
        }
    }

    public class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod is not null && targetMethod.ReturnType != typeof(void) && targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
    }

    private sealed class StubPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.MultiChannelMonitoring | PlatformCapabilities.BackgroundStreamMonitoring;
        public bool IsEnabled => true;
        public bool IsConnected => false;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
    }

    private sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Offline;
        public StreamInfo? CurrentStream => null;
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, null, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class FakeAdapter(StreamingPlatform platform, Func<IReadOnlyList<PlatformAccount>> listAccounts) : IPlatformChannelAdapter
    {
        public StreamingPlatform Platform => platform;
        public PlatformCapabilities Capabilities => PlatformCapabilities.MultiChannelMonitoring | PlatformCapabilities.BackgroundStreamMonitoring;
        public IReadOnlyList<PlatformAccount> ListAccounts() => listAccounts();
        public Task<ResolvedChannelIdentity?> ResolveChannelIdentityAsync(string rawInput, string? preferredContextId, CancellationToken cancellationToken) => Task.FromResult<ResolvedChannelIdentity?>(null);
        public Task<ChannelAccessVerification> VerifyChannelAccessAsync(ChannelKey channel, PlatformAuthRole role, string contextId, CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelAccessVerification(true, "id"));
        public Task<ChannelLiveProbeResult> ProbeChannelLiveAsync(ChannelCatalogEntry channel, CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelLiveProbeResult(false, false, null));
    }

    private sealed class StubTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("tsm_viss", "tsm_viss", false, true);
        public void BeginSession() { }
        public void EndSession() { }
    }
}

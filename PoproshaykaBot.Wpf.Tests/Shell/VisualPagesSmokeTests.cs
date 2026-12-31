using CommunityToolkit.Mvvm.ComponentModel;
using KeepShell.Bootstrap;
using KeepShell.Mcp;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using KeepShell.ViewModels;
using KeepShell.Views.Controls;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.Views;
using PoproshaykaBot.Wpf.Views.Settings;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using KeepShellMcpOptions = KeepShell.Mcp.McpServerOptions;

namespace PoproshaykaBot.Wpf.Tests.Shell;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
public sealed class VisualPagesSmokeTests
{
    private ResourceDictionary[]? _previousMergedDictionaries;
    private string? _previousThemeKey;
    private double _previousScale;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        PackScheme.Ensure();
        _previousMergedDictionaries = Application.Current?.Resources.MergedDictionaries.ToArray();
        _previousThemeKey = ThemeManager.Current?.Key;
        _previousScale = FontScaleManager.Current;

        var application = TestResources.Ensure();

        if (_previousMergedDictionaries is { Length: > 0 })
        {
            application.Resources.MergedDictionaries.Clear();
            foreach (var source in AppResources.All)
            {
                application.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = source });
            }
        }

        ThemeManager.Register(ThemeManager.DefaultLight);
        ThemeManager.Register(ThemeManager.DefaultDark);
        ThemeManager.Apply(ThemeManager.DefaultLight.Key);
        FontScaleManager.Initialize(FontScaleManager.DefaultScale);
        AppScaledSizes.Register(application);
    }

    [TearDown]
    public void TearDown()
    {
        FontScaleManager.Apply(FontScaleManager.DefaultScale);
        ThemeManager.Apply(ThemeManager.DefaultLight.Key);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (_previousMergedDictionaries is { Length: > 0 })
        {
            application.Resources.MergedDictionaries.Clear();
            foreach (var dictionary in _previousMergedDictionaries)
            {
                application.Resources.MergedDictionaries.Add(dictionary);
            }
        }

        ThemeManager.Apply(_previousThemeKey ?? ThemeManager.DefaultLight.Key);
        FontScaleManager.Apply(_previousScale);
        AppScaledSizes.Register(application);
    }

    [TestCase(typeof(DashboardView))]
    [TestCase(typeof(MultistreamPageView))]
    [TestCase(typeof(UserStatisticsPageView))]
    [TestCase(typeof(StreamHistoryPageView))]
    [TestCase(typeof(BotPageView))]
    [TestCase(typeof(CommandsPageView))]
    [TestCase(typeof(SettingsPageView))]
    public void PageHost_отдаёт_элементы_автоматизации_только_для_текущей_страницы(Type pageType)
    {
        var page = (UserControl)Activator.CreateInstance(pageType)!;
        var retainedPage = new NavigationItem("Проверяемая страница", default, new AutomationPageContent(page)) { KeepAlive = true };
        var pageHost = new PageHost { Page = retainedPage };
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(ContentPresenter.ContentProperty, new Binding(nameof(AutomationPageContent.View)));
        pageHost.Resources.Add(new DataTemplateKey(typeof(AutomationPageContent)),
            new DataTemplate(typeof(AutomationPageContent)) { VisualTree = presenter });
        using var host = VisualTestHost.Show(CreateHostWindow(pageHost), 970, 700);
        host.Settle();
        var peer = UIElementAutomationPeer.CreatePeerForElement(pageHost)!;
        var children = peer.GetChildren();
        Assert.That(children, Is.Not.Empty);

        pageHost.Page = null;
        host.Settle();

        Assert.That(page.IsLoaded, Is.True);
        Assert.That(page.IsVisible, Is.False);
        Assert.That(peer.GetChildren(), Is.Empty);

        pageHost.Page = retainedPage;
        host.Settle();
        Assert.That(peer.GetChildren(), Is.EqualTo(children));
    }

    private sealed class AutomationPageContent(FrameworkElement view) : ObservableObject
    {
        public FrameworkElement View { get; } = view;
    }

    [TestCase(1.0)]
    [TestCase(1.6)]
    public void AppearanceSettingsView_отрисовывается_и_переключает_темы_при_любом_масштабе(double scale)
    {
        FontScaleManager.Apply(scale);

        var settings = new MemorySettings();
        using var themeSelection = new ThemeSelectionViewModel(settings);
        var vm = new AppearanceSettingsSectionViewModel(themeSelection, new ShellPreferences(settings));

        using var bindingErrors = BindingErrorSink.Attach();
        bindingErrors.Clear();

        var view = new AppearanceSettingsView { DataContext = vm };
        var window = CreateHostWindow(new ScrollViewer { Content = view });

        using var host = VisualTestHost.Show(window, 1024, 640);
        host.Settle();

        var switcher = Descendants<ThemeSwitcher>(view).Single();
        var fontScaleField = Descendants<FontScaleField>(view).Single();
        var toggleStyle = Application.Current!.TryFindResource("CheckBox.ToggleSwitch");
        var toggles = Descendants<CheckBox>(view)
            .Where(static toggle => toggle.Content is "Показывать заголовок страницы" or "Показывать всплывающие уведомления")
            .ToArray();
        var lightBg = PaletteBrushColor(ThemeManager.DefaultLight.Palette);
        var darkBg = PaletteBrushColor(ThemeManager.DefaultDark.Palette);

        Assert.Multiple(() =>
        {
            Assert.That(switcher.ActualWidth, Is.GreaterThan(0));
            Assert.That(switcher.ActualHeight, Is.GreaterThan(0));
            Assert.That(fontScaleField.ActualWidth, Is.GreaterThan(0));
            Assert.That(fontScaleField.ActualHeight, Is.GreaterThan(0));
            Assert.That(toggles, Has.Length.EqualTo(2));
            Assert.That(toggles.All(toggle => ReferenceEquals(toggle.Style, toggleStyle) && toggle.ActualWidth > 0 && toggle.ActualHeight > 0), Is.True);
            Assert.That(BackgroundColor(window), Is.EqualTo(lightBg));
        });

        themeSelection.Select(ThemeManager.DefaultDark.Key);
        host.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(ThemeManager.Current?.Key, Is.EqualTo(ThemeManager.DefaultDark.Key));
            Assert.That(BackgroundColor(window), Is.EqualTo(darkBg));
        });

        themeSelection.Select(ThemeManager.DefaultLight.Key);
        host.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(ThemeManager.Current?.Key, Is.EqualTo(ThemeManager.DefaultLight.Key));
            Assert.That(BackgroundColor(window), Is.EqualTo(lightBg));
            Assert.That(bindingErrors.Count, Is.Zero, () => bindingErrors.Report);
        });
    }

    [Test]
    public async Task AutoMessages_сохраняет_выбор_и_даёт_доступ_с_клавиатуры()
    {
        var directory = Directory.CreateTempSubdirectory("pb-visual-auto-messages-");
        try
        {
            var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(directory.FullName, "settings.json"));
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var registry = new ChatPlatformRegistry([]);
            var targets = new DefaultBroadcastPlatformTargetsProvider();
            await using var scheduler = new BroadcastScheduler(
                new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance), targets, settings, bus,
                TimeProvider.System, NullLogger<BroadcastScheduler>.Instance);
            var prompt = new FakeUnsavedChangesPrompt { Answer = UnsavedChangesDecision.Stay };
            using var page = new AutoMessagesPageViewModel(
                settings, new PollsStore(filePath: Path.Combine(directory.FullName, "polls.json")), prompt, registry,
                targets, new BroadcastProfilesStore(filePath: Path.Combine(directory.FullName, "broadcast-profiles.json")),
                scheduler, new BotMessagingNavigation(), bus, NullLogger<AutoMessagesPageViewModel>.Instance,
                new StubBroadcastState(false), new StubDialogService());
            var view = new AutoMessagesPageView { DataContext = page };
            using var errors = BindingErrorSink.Attach();
            errors.Clear();
            using var host = VisualTestHost.Show(CreateHostWindow(view), 760, 480);
            host.Settle();

            var list = (ListBox)view.FindName("RulesList");
            var editor = Descendants<TextBox>(view).Single(box => AutomationProperties.GetName(box) == "Текст сообщения");
            editor.Text = "Привет, {username}!";
            host.Settle();
            list.SelectedItem = page.Options.Single(item => item.Key == "farewell");
            host.Settle();
            var save = Descendants<Button>(view).Single(button => button.Content is "Сохранить");

            Assert.Multiple(() =>
            {
                Assert.That(page.SelectedOption.Key, Is.EqualTo("welcome"));
                Assert.That(list.SelectedItem, Is.SameAs(page.SelectedOption));
                Assert.That(page.Preview, Is.EqualTo("Привет, Алекс!"));
                Assert.That(editor.Focusable && KeyboardNavigation.GetIsTabStop(editor), Is.True);
                Assert.That(save.IsEnabled && save.Focusable && KeyboardNavigation.GetIsTabStop(save), Is.True);
                Assert.That(errors.Count, Is.Zero, () => errors.Report);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AutomaticMessageRulesView_SavesTheExplicitObsDestinationThroughTheEditor()
    {
        var directory = Directory.CreateTempSubdirectory("pb-visual-automatic-rules-");
        try
        {
            string FilePath(string name) => Path.Combine(directory.FullName, name);
            var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, FilePath("settings.json"));
            var polls = new PollsStore(filePath: FilePath("polls.json"));
            var store = new AutomaticMessageStore(settings, polls, filePath: FilePath("automatic-messages.json"));
            var catalog = new ChannelCatalogStore(filePath: FilePath("channels.json"));
            var education = new ChannelKey(StreamingPlatform.YouTube, "education");
            catalog.Mutate(data => data.Channels.Add(new()
            {
                Platform = education.Platform, ChannelId = education.ChannelId, DisplayName = "Образование",
                ObsOutputName = "Образовательный эфир", IsConfigured = true,
            }));
            var profiles = new BroadcastProfilesStore(filePath: FilePath("profiles.json"));
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var targets = new DefaultBroadcastPlatformTargetsProvider();
            await using var scheduler = new BroadcastScheduler(
                new BroadcastMessenger(new ChatPlatformRegistry([]), NullLogger<BroadcastMessenger>.Instance),
                targets, settings, bus, TimeProvider.System, NullLogger<BroadcastScheduler>.Instance, profiles);
            var vm = new AutomaticMessageRulesViewModel(store, catalog, profiles, scheduler,
                new FakeUnsavedChangesPrompt { Answer = UnsavedChangesDecision.Discard },
                new StubDialogService(), settings, polls);
            vm.Refresh();
            var view = new AutomaticMessageRulesView { DataContext = vm };
            using var errors = BindingErrorSink.Attach();
            errors.Clear();
            using var host = VisualTestHost.Show(CreateHostWindow(view), 970, 850);
            host.Settle();
            Assert.That(vm.Groups.All(group => !group.IsExpanded), Is.True);

            void Invoke(string content)
            {
                var button = Descendants<Button>(view).Single(item => Equals(item.Content, content));
                Assert.That(button.Focusable && KeyboardNavigation.GetIsTabStop(button), Is.True, content);
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                host.Settle();
            }

            Invoke("_Добавить правило");
            Invoke("_Сохранить");
            Assert.That(vm.Status, Is.EqualTo("Укажите название правила."));
            ((TextBox)view.FindName("RuleName")).Text = "Приглашение на игровую часть";
            ((ComboBox)view.FindName("Trigger")).SelectedItem = vm.Events.Single(item => item.Trigger == AutomaticMessageTrigger.ObsOutputStopped);
            host.Settle();
            ((ComboBox)view.FindName("Output")).SelectedItem = "Образовательный эфир";
            ((TextBox)view.FindName("MessageText")).Text = "Продолжение на https://youtube.com/@games";
            CheckBox Check(string text) => Descendants<CheckBox>(view).Single(item => Equals(item.Content, text));
            void Toggle(string text)
            {
                var check = Check(text);
                Assert.That(check.Focusable && KeyboardNavigation.GetIsTabStop(check), Is.True, text);
                ((IToggleProvider)new ToggleButtonAutomationPeer(check).GetPattern(PatternInterface.Toggle)!).Toggle();
                host.Settle();
            }
            Toggle("Основной выход Twitch активен");
            Toggle("В тот же чат");
            Toggle("YouTube · Образование");
            Invoke("_Сохранить");

            var reopened = new AutomaticMessageStore(settings, polls, filePath: FilePath("automatic-messages.json"));
            var rule = reopened.Load().Rules.Single(item => item.Trigger == AutomaticMessageTrigger.ObsOutputStopped);
            Assert.Multiple(() =>
            {
                Assert.That(rule.Name, Is.EqualTo("Приглашение на игровую часть"));
                Assert.That(rule.ObsOutputName, Is.EqualTo("Образовательный эфир"));
                Assert.That(rule.Conditions.RequirePrimaryTwitchOutput, Is.True);
                Assert.That(rule.Destinations, Is.EqualTo(new[] { new AutomaticMessageDestination(AutomaticMessageDestinationKind.Channel, education) }));
                Assert.That(vm.Status, Is.EqualTo("Правило сохранено."));
                Assert.That(errors.Count, Is.Zero, () => errors.Report);
            });

            var profileId = Guid.NewGuid();
            profiles.Mutate(data => data.Profiles.Add(new() { Id = profileId, Name = "Игры" }));
            Invoke("_Копировать");
            vm.Block = Guid.Empty;
            vm.ProfileChoices.Single(choice => choice.Value == profileId).IsSelected = true;
            Invoke("_Сохранить");

            var copied = store.Load().Rules.Single(item => item.Id == vm.Draft!.Id);
            Assert.That(copied.Id, Is.Not.EqualTo(rule.Id));
            Assert.That(copied.Destinations, Is.EqualTo(rule.Destinations));
            Assert.That(copied.AlternativeBlockId, Is.Not.Null);
            var originalRow = vm.Groups.SelectMany(group => group.Rows).Single(row => row.Rule.Id == rule.Id);
            vm.OpenCommand.Execute(originalRow);
            vm.Block = copied.AlternativeBlockId;
            Invoke("_Сохранить");
            Invoke("Выше в блоке");
            vm.FilterProfile = profileId;

            var visible = vm.Groups.Single(group => group.Event.Trigger == AutomaticMessageTrigger.ObsOutputStopped).Rows;
            Assert.That(visible.Select(row => row.Rule.Id), Is.EqualTo(new[] { rule.Id, copied.Id }));
            Assert.That(errors.Count, Is.Zero, () => errors.Report);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void CommandsPageView_управляет_опросом_через_IsVisibleChanged_без_ошибок_привязки()
    {
        var directory = Directory.CreateTempSubdirectory("pb-visual-commands-");

        try
        {
            var settingsManager = new SettingsManager(
                NullLogger<SettingsManager>.Instance,
                Path.Combine(directory.FullName, "settings.json"));
            var commandStore = new CommandSettingsStore(null, Path.Combine(directory.FullName, "commands.json"));
            var usage = new CommandUsageRepository(TimeProvider.System);
            var processor = new ChatCommandProcessor(
                Enumerable.Range(1, 25).Select(i => new StubChatCommand($"команда{i:D2}")),
                commandStore,
                usage,
                NullLogger<ChatCommandProcessor>.Instance,
                "!");
            var dispatcher = new ManualUiDispatcher();

            var vm = new CommandsPageViewModel(
                processor,
                commandStore,
                settingsManager,
                usage,
                new FakeUnsavedChangesPrompt(),
                new AccountsStore(null, Path.Combine(directory.FullName, "accounts.json")),
                NullLogger<CommandsPageViewModel>.Instance,
                uiDispatcher: dispatcher);

            using var bindingErrors = BindingErrorSink.Attach();
            bindingErrors.Clear();

            var view = new CommandsPageView { DataContext = vm };
            var window = CreateHostWindow(view);

            using var host = VisualTestHost.Show(window, 1024, 640);
            host.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(view.ActualWidth, Is.GreaterThan(0));
                Assert.That(view.ActualHeight, Is.GreaterThan(0));
                Assert.That(dispatcher.Timers, Has.Count.EqualTo(1));
                Assert.That(dispatcher.Timers[0].IsRunning, Is.True);
            });

            view.Visibility = Visibility.Collapsed;
            host.Settle();
            Assert.That(dispatcher.Timers[0].IsRunning, Is.False);

            Assert.That(vm.TrySelect("команда25"), Is.True);
            view.Visibility = Visibility.Visible;
            host.Settle();

            var list = (ListBox)view.FindName("CommandList");
            var last = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(vm.SelectedRow);
            var position = last.TranslatePoint(new Point(), list);
            Assert.Multiple(() =>
            {
                Assert.That(dispatcher.Timers[0].IsRunning, Is.True);
                Assert.That(position.Y, Is.GreaterThanOrEqualTo(0));
                Assert.That(position.Y + last.ActualHeight, Is.LessThanOrEqualTo(list.ActualHeight));
                Assert.That(bindingErrors.Count, Is.Zero, () => bindingErrors.Report);
            });
        }
        finally
        {
            if (Directory.Exists(directory.FullName))
            {
                Directory.Delete(directory.FullName, recursive: true);
            }
        }
    }

    [Test]
    public async Task AutoMessages_вторая_рассылка_сохраняет_выбор_профиль_и_предпросмотр()
    {
        var directory = Directory.CreateTempSubdirectory("pb-selected-rule-");
        try
        {
            var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(directory.FullName, "settings.json"));
            var profiles = new BroadcastProfilesStore(filePath: Path.Combine(directory.FullName, "profiles.json"));
            var other = Guid.NewGuid();
            settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts.Add(new() { MessageTemplate = "До правки", BroadcastProfileIds = [other] }));
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var registry = new ChatPlatformRegistry([new StubBroadcastPlatform()]);
            var targets = new DefaultBroadcastPlatformTargetsProvider();
            await using var scheduler = new BroadcastScheduler(new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance),
                targets, settings, bus, TimeProvider.System, NullLogger<BroadcastScheduler>.Instance, profiles);
            var navigation = new BotMessagingNavigation();
            Guid? opened = null;
            navigation.ProfileTargetsRequested += id => opened = id;
            var prompt = new FakeUnsavedChangesPrompt { Answer = UnsavedChangesDecision.Save };
            using var page = new AutoMessagesPageViewModel(settings, new PollsStore(filePath: Path.Combine(directory.FullName, "polls.json")),
                prompt, registry, targets, profiles, scheduler, navigation, bus, NullLogger<AutoMessagesPageViewModel>.Instance,
                new StubBroadcastState(true), new StubDialogService());
            profiles.Mutate(s =>
            {
                s.Profiles.Add(new() { Id = other, Name = "Турниры" });
                foreach (var name in new[] { "Музыка", "Игры", "Общение" }) s.Profiles.Add(new() { Name = name });
            });
            using var errors = BindingErrorSink.Attach();
            errors.Clear();
            scheduler.Start("test-channel");
            page.TryOpen("broadcast");
            var view = new AutoMessagesPageView { DataContext = page };
            using var host = VisualTestHost.Show(CreateHostWindow(view), 970, 1050);
            host.Settle();
            var rows = (ListBox)view.FindName("BroadcastRows");
            var choices = (ItemsControl)view.FindName("ProfileChips");
            var send = Descendants<Button>(view).Single(b => Equals(b.Content, "Отправить сейчас"));
            var menuButton = (Button)view.FindName("BroadcastMenuButton");
            void Invoke(Button button)
            {
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                host.Settle();
            }
            Assert.That(send.IsEnabled, Is.True);
            Assert.That(AutomationProperties.GetHelpText(send), Is.Null.Or.Empty);
            Assert.That(page.NextScheduledSend, Does.Contain("Следующая отправка"));
            var editor = (TextBox)view.FindName("BroadcastMessage");
            var save = (Button)view.FindName("SaveButton");
            var original = page.ListedBroadcast;
            rows.SelectedIndex = 1;
            view.Visibility = Visibility.Collapsed;
            host.Settle();
            Assert.That(page.ListedBroadcast, Is.SameAs(original), "Скрытая страница не должна менять выбор отложенным действием");
            view.Visibility = Visibility.Visible;
            host.Settle();
            Assert.That(rows.SelectedItem, Is.SameAs(original));
            rows.SelectedIndex = 1;
            host.Settle();
            ToggleButton Chip(string name) => Descendants<ToggleButton>(choices).Single(button => Equals(button.Content, name));
            void ClickChip(string name)
            {
                ((IToggleProvider)new ToggleButtonAutomationPeer(Chip(name)).GetPattern(PatternInterface.Toggle)!).Toggle();
                host.Settle();
            }
            AppSettings ReadDisk() => new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(directory.FullName, "settings.json")).Current;
            Assert.That(rows.IsVisible && editor.IsVisible && choices.IsVisible, Is.True);
            Assert.That(rows.TranslatePoint(new Point(rows.ActualWidth, 0), view).X, Is.LessThan(editor.TranslatePoint(new Point(0, 0), view).X));
            Assert.That(editor.Text, Is.EqualTo("До правки"));
            Assert.That(Chip("Турниры").IsChecked, Is.True);
            Assert.That(page.HasUnsavedChanges, Is.False);
            ClickChip("Музыка");
            Assert.That(Chip("Турниры").IsChecked, Is.True);
            Assert.That(Chip("Музыка").IsChecked, Is.True);
            var music = page.ProfileChips.Single(chip => chip.Name == "Музыка").Id!.Value;
            ClickChip("Все профили");
            Assert.That(Chip("Музыка").IsChecked, Is.False);
            Assert.That(Chip("Турниры").IsChecked, Is.False);
            Assert.That(Chip("Все профили").IsChecked, Is.True);
            ClickChip("Все профили");
            Assert.That(Chip("Все профили").IsChecked, Is.True);
            ClickChip("Турниры");
            ClickChip("Музыка");
            var id = page.SelectedBroadcast!.Id;
            page.Enabled = true;
            editor.Text = "После {counter}";
            rows.SelectedIndex = 0;
            host.Settle();
            Assert.That(Chip("Все профили").IsChecked, Is.True);
            rows.SelectedIndex = 1;
            host.Settle();
            Assert.That(editor.Text, Is.EqualTo("После {counter}"));
            Assert.That(page.Preview, Is.EqualTo("После 3"));
            Assert.That(page.HasUnsavedChanges, Is.True);
            page.Broadcasts[0].Enabled = false;
            Assert.That(send.IsEnabled, Is.False);
            Assert.That(AutomationProperties.GetHelpText(send), Does.Contain("сохраните изменения"));
            Assert.That(page.NextScheduledSend, Is.Null);
            Assert.That(save.IsEnabled, Is.True);
            Invoke(save);
            opened = Guid.Empty;
            Invoke(Descendants<Button>(view).Single(b => b.Command == page.OpenProfileTargetsCommand));
            Assert.Multiple(() =>
            {
                Assert.That(page.SelectedBroadcast!.Id, Is.EqualTo(id));
                Assert.That(rows.SelectedIndex, Is.EqualTo(1));
                Assert.That(Chip("Турниры").IsChecked, Is.True);
                Assert.That(page.HasUnsavedChanges || save.IsEnabled, Is.False);
                var saved = ReadDisk().Twitch.AutoBroadcast.Broadcasts.Single(rule => rule.Id == id);
                Assert.That(saved.BroadcastProfileIds, Is.EquivalentTo(new[] { other, music }));
                Assert.That(saved.MessageTemplate, Is.EqualTo("После {counter}"));
                Assert.That(errors.Count, Is.Zero, () => errors.Report);
                Assert.That(page.Broadcasts[0].ScheduleSummary, Does.Contain("Выключена"));
                Assert.That(page.Preview, Is.EqualTo("После 3"));
                Assert.That(opened, Is.Null);
                Assert.That(page.SendNowCommand.CanExecute(null), Is.False);
                Assert.That(AutomationProperties.GetHelpText(send), Does.Contain("Примените один из выбранных профилей"));
                Assert.That(page.ConditionHint, Does.Contain("сообщение будет пропущено"));
                Assert.That(scheduler.EligibleCount, Is.Zero);
                Assert.That(scheduler.IsActive, Is.True);
            });
            var rules = (ListBox)view.FindName("RulesList");
            page.AddBroadcastCommand.Execute(null);
            var added = page.SelectedBroadcast!;
            var missing = Guid.NewGuid();
            added.BroadcastProfileIds = [missing];
            host.Settle();
            Assert.That(Chip("Профиль удалён").IsChecked, Is.True);
            Assert.That(page.ConditionHint, Does.Contain("удалены"));
            ClickChip("Игры");
            rows.SelectedIndex = 1;
            host.Settle();
            Assert.That(page.ProfileChips.Any(chip => chip.Id == missing), Is.False);
            editor.Text = "Через диалог";
            rules.SelectedItem = page.OtherOptions.Single(o => o.Key == "farewell");
            host.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(page.SelectedOption.Key, Is.EqualTo("farewell"));
                Assert.That(rules.SelectedItem, Is.SameAs(page.SelectedOption));
                Assert.That(prompt.AskCount, Is.EqualTo(1));
                Assert.That(page.HasUnsavedChanges, Is.False);
                var saved = ReadDisk().Twitch.AutoBroadcast.Broadcasts;
                Assert.That(saved.Single(rule => rule.Id == id).MessageTemplate, Is.EqualTo("Через диалог"));
                Assert.That(saved.Single(rule => rule.Id == added.Id).CanSchedule, Is.False);
                Assert.That(saved.Single(rule => rule.Id == added.Id).BroadcastProfileIds, Does.Contain(missing));
            });
            Assert.That(rows.IsVisible, Is.True);
            Assert.That(rows.SelectedItem, Is.Null, "Подсвечивается только открытое автосообщение");
            page.Template = "Несохранённое прощание";
            prompt.Answer = UnsavedChangesDecision.Stay;
            rows.SelectedIndex = 1;
            host.Settle();
            Assert.That(page.SelectedOption.Key, Is.EqualTo("farewell"));
            Assert.That(rows.SelectedItem, Is.Null);
            Assert.That(rows.SelectedIndex, Is.EqualTo(-1));
            Assert.That(prompt.AskCount, Is.EqualTo(2));
            Assert.That(page.Template, Is.EqualTo("Несохранённое прощание"));
            prompt.Answer = UnsavedChangesDecision.Save;
            rows.SelectedIndex = 1;
            host.Settle();
            Assert.That(page.IsBroadcast, Is.True, $"Выбранное правило: {page.SelectedOption.Key}; строка: {rows.SelectedIndex}; запросов: {prompt.AskCount}; сообщение: {page.Notice}");
            Assert.That(page.SelectedBroadcast!.Id, Is.EqualTo(id));
            Assert.That(rows.SelectedItem, Is.SameAs(page.SelectedBroadcast));
            Assert.That(rules.SelectedItem, Is.Null);
            Assert.That(page.Broadcasts, Has.Count.EqualTo(3));
            Invoke(menuButton);
            var menu = menuButton.ContextMenu!;
            Assert.That(menu.IsOpen, Is.True);
            var remove = menu.Items.OfType<MenuItem>().Single();
            Assert.That(remove.Header, Is.EqualTo("Удалить рассылку"));
            ((IInvokeProvider)new MenuItemAutomationPeer(remove).GetPattern(PatternInterface.Invoke)!).Invoke();
            host.Settle();
            Assert.That(page.Broadcasts.Select(item => item.Id), Does.Not.Contain(id));
            Assert.That(ReadDisk().Twitch.AutoBroadcast.Broadcasts.Any(item => item.Id == id), Is.True);
            page.RemoveBroadcastCommand.Execute(null);
            page.RemoveBroadcastCommand.Execute(null);
            host.Settle();
            Assert.That(editor.IsVisible, Is.False);
            Assert.That(page.SelectedBroadcast, Is.Null);
            page.AddBroadcastCommand.Execute(null);
            host.Settle();
            Assert.That(editor.IsVisible, Is.True);
            Assert.That(errors.Count, Is.Zero, () => errors.Report);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AutoMessages_не_подтверждает_переход_или_сохранение_при_отказе_записи()
    {
        var directory = Directory.CreateTempSubdirectory("pb-unsaved-broadcast-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, path);
            settings.Mutate(s => s.Twitch.AutoBroadcast.Broadcasts[0].Name = "До правки");
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var registry = new ChatPlatformRegistry([]);
            var targets = new DefaultBroadcastPlatformTargetsProvider();
            await using var scheduler = new BroadcastScheduler(new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance),
                targets, settings, bus, TimeProvider.System, NullLogger<BroadcastScheduler>.Instance);
            using var page = new AutoMessagesPageViewModel(settings, new PollsStore(filePath: Path.Combine(directory.FullName, "polls.json")),
                new FakeUnsavedChangesPrompt { Answer = UnsavedChangesDecision.Save }, registry, targets,
                new BroadcastProfilesStore(filePath: Path.Combine(directory.FullName, "profiles.json")), scheduler, new BotMessagingNavigation(), bus,
                NullLogger<AutoMessagesPageViewModel>.Instance, new StubBroadcastState(false), new StubDialogService());
            page.TryOpen("broadcast");
            page.SelectedBroadcast!.Name = "После правки";
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                page.SaveCommand.Execute(null);
                Assert.That(page.Notice, Does.Contain("не сохранились"));
                Assert.That(page.TryOpen("farewell"), Is.False);
                Assert.That(page.IsBroadcast && page.HasUnsavedChanges, Is.True);
                Assert.That(page.SelectedBroadcast.Name, Is.EqualTo("После правки"));
            }
            string SavedName() => new SettingsManager(NullLogger<SettingsManager>.Instance, path).Current.Twitch.AutoBroadcast.Broadcasts[0].Name;
            Assert.That(SavedName(), Is.EqualTo("До правки"));
            Assert.That(page.TryOpen("farewell"), Is.True);
            Assert.That(SavedName(), Is.EqualTo("После правки"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestCase(true, false, false, true, true)]
    [TestCase(false, true, true, true, false)]
    [TestCase(false, true, false, false, true)]
    public async Task AutoMessages_применяет_режим_к_текущему_таймеру(
        bool live, bool initiallyActive, bool confirm, bool expectedEnabled, bool expectedActive)
    {
        var directory = Directory.CreateTempSubdirectory("pb-broadcast-mode-");
        try
        {
            var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(directory.FullName, "settings.json"));
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var registry = new ChatPlatformRegistry([new StubBroadcastPlatform()]);
            var targets = new DefaultBroadcastPlatformTargetsProvider();
            await using var scheduler = new BroadcastScheduler(
                new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance), targets, settings, bus,
                TimeProvider.System, NullLogger<BroadcastScheduler>.Instance);
            using var page = new AutoMessagesPageViewModel(
                settings, new PollsStore(filePath: Path.Combine(directory.FullName, "polls.json")),
                new FakeUnsavedChangesPrompt(), registry, targets,
                new BroadcastProfilesStore(filePath: Path.Combine(directory.FullName, "broadcast-profiles.json")),
                scheduler, new BotMessagingNavigation(), bus, NullLogger<AutoMessagesPageViewModel>.Instance,
                new StubBroadcastState(live), new StubDialogService(confirm));
            if (initiallyActive)
            {
                scheduler.Start("test-channel");
            }

            Assert.That(page.TryOpen("broadcast"), Is.True);
            if (!initiallyActive)
            {
                Assert.That(page.SendNowCommand.CanExecute(null), Is.False);
                Assert.That(page.SendHint, Does.Contain("отправку по расписанию"));
                Assert.That(page.CanManageManualSchedule, Is.True);
            }
            page.Enabled = true;
            Assert.That(page.TrySaveDraft(), Is.EqualTo(expectedEnabled));

            Assert.Multiple(() =>
            {
                Assert.That(settings.Current.Twitch.AutoBroadcast.AutoBroadcastEnabled, Is.EqualTo(expectedEnabled));
                Assert.That(scheduler.IsActive, Is.EqualTo(expectedActive));
                if (expectedEnabled && !expectedActive)
                {
                    Assert.That(page.TimerLabel, Is.EqualTo("Отправка по расписанию остановлена"));
                    Assert.That(page.SendHint, Does.Contain("с началом эфира"));
                    Assert.That(page.SendNowCommand.CanExecute(null), Is.False);
                }
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void McpSettingsSectionView_при_1024x640_и_1_6x_размещает_SettingRowPanel_и_ToggleSwitch_без_ошибок_привязки()
    {
        FontScaleManager.Apply(1.6);

        var options = new KeepShellMcpOptions
        {
            ServerName = "poproshaykabot",
            AppName = AppInfo.Name,
            AppVersion = AppInfo.Version,
            DefaultPort = 7656,
            ShotsDirectory = Path.Combine(Path.GetTempPath(), "pb-visual-mcp-shots"),
        };
        var preferences = new McpPreferences(new MemorySettings(), options, isElevated: false);
        using var server = new McpServerHost(
            preferences,
            automation: null,
            dispatch: null,
            options,
            new EmptyServiceProvider(),
            NullLoggerFactory.Instance,
            NullLogger<McpServerHost>.Instance);
        using var vm = new McpSettingsSectionViewModel(
            preferences,
            server,
            options,
            new StubDialogService(),
            new StubClipboardService());

        using var bindingErrors = BindingErrorSink.Attach();
        bindingErrors.Clear();

        var view = new McpSettingsSectionView { DataContext = vm };
        var window = CreateHostWindow(new ScrollViewer { Content = view });

        using var host = VisualTestHost.Show(window, 1024, 640);
        host.Settle();

        var rows = Descendants<SettingRowPanel>(view).ToArray();
        var toggles = Descendants<CheckBox>(view).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.Not.Empty);
            Assert.That(rows.All(static row => row.ActualWidth > 0 && row.ActualHeight > 0), Is.True);
            Assert.That(toggles, Is.Not.Empty);
            Assert.That(toggles.All(static toggle => toggle.ActualWidth > 0 && toggle.ActualHeight > 0), Is.True);
            Assert.That(bindingErrors.Count, Is.Zero, () => bindingErrors.Report);
        });
    }

    private static Window CreateHostWindow(FrameworkElement content)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            Content = content,
        };
        window.SetResourceReference(Control.BackgroundProperty, "Bg.Base");
        window.SetResourceReference(Control.ForegroundProperty, "Fg.Primary");
        window.SetResourceReference(Control.FontFamilyProperty, "Font.Sans");
        window.SetResourceReference(Control.FontSizeProperty, "Font.Size.M");
        return window;
    }

    private static Color BackgroundColor(Control control) =>
        ((SolidColorBrush)control.Background).Color;

    private static Color PaletteBrushColor(Uri paletteUri)
    {
        var palette = new ResourceDictionary { Source = paletteUri };
        return ((SolidColorBrush)palette["Bg.Base"]).Color;
    }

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

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class StubChatCommand(string canonical) : IChatCommand
    {
        public string Canonical => canonical;
        public IReadOnlyCollection<string> Aliases => [];
        public string Description => canonical;
        public PlatformCapabilities RequiredCapabilities => PlatformCapabilities.None;
        public bool CanExecute(CommandContext context) => true;
        public Task<OutgoingMessage?> ExecuteAsync(CommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult<OutgoingMessage?>(null);
    }

    private sealed class StubClipboardService : IClipboardService
    {
        public bool TrySetText(string? text) => true;
    }

    private sealed class StubDialogService(bool? answer = null) : IDialogService
    {
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => answer ?? defaultYes;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => defaultYes;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }

    private sealed record StubBroadcastState(bool IsAnyLive) : IBroadcastState
    {
        public Guid? CurrentBroadcastId => null;
        public IReadOnlySet<StreamingPlatform> LivePlatforms =>
            IsAnyLive ? new HashSet<StreamingPlatform> { StreamingPlatform.Twitch } : new HashSet<StreamingPlatform>();
        public bool IsPlatformLive(StreamingPlatform platform) => IsAnyLive && platform == StreamingPlatform.Twitch;
    }

    private sealed class StubBroadcastPlatform : IChatPlatform
    {
        public StreamingPlatform Id => StreamingPlatform.Twitch;
        public string DisplayName => "Twitch";
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public IStreamStatus StreamStatus => throw new NotSupportedException();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public string ConfiguredChannel => "test-channel";
    }
}

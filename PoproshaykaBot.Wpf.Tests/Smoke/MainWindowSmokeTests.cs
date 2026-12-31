using System.IO;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using NUnit.Framework.Interfaces;

namespace PoproshaykaBot.Wpf.Tests.Smoke;

[TestFixture]
[NonParallelizable]
[SingleThreaded]
public class MainWindowSmokeTests
{
    private const string WindowInspection = "WindowInspection";

    [SetUp]
    public void Setup()
    {
        _session ??= SmokeTestSession.Launch(new() { SeedConfiguredSettings = true });
    }

    [TearDown]
    public void TearDown()
    {
        var context = TestContext.CurrentContext;
        if (context.Result.Outcome.Status != TestStatus.Passed ||
            !context.Test.Properties["Category"].Contains(WindowInspection))
        {
            try
            {
                _session?.Dispose();
            }
            finally
            {
                _session = null;
            }
        }
    }

    [OneTimeTearDown]
    public void CloseSession() => _session?.Dispose();

    private const string ExpectedTitle = "PoproshaykaBot";
    private static readonly TimeSpan ContentAppearTimeout = TimeSpan.FromSeconds(15);

    private SmokeTestSession? _session;

    [Test]
    [Category(WindowInspection)]
    public void MainWindow_ShouldLaunch()
    {
        Assert.That(_session!.MainWindow.IsAvailable, Is.True, "Главное окно должно быть доступно после запуска");
    }

    [Test]
    [Category(WindowInspection)]
    public void MainWindow_ShouldHaveBotTitle()
    {
        var title = _session!.MainWindow.Title;
        Assert.That(title, Is.EqualTo(ExpectedTitle),
            $"Заголовок окна должен быть '{ExpectedTitle}', получено: '{title}'");
    }

    [Test]
    [Category(WindowInspection)]
    public void MainWindow_ShouldBeResizable()
    {
        Assert.That(_session!.MainWindow.Patterns.Transform.IsSupported, Is.True,
            "Главное окно должно поддерживать Transform pattern (resize/move)");
    }

    [Test]
    [Category(WindowInspection)]
    public void MainWindow_ShouldHaveNonZeroBounds()
    {
        var bounds = _session!.MainWindow.BoundingRectangle;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.Width, Is.GreaterThan(0), "Ширина окна должна быть положительной");
            Assert.That(bounds.Height, Is.GreaterThan(0), "Высота окна должна быть положительной");
        }
    }

    [Test]
    [Category(WindowInspection)]
    public void MainWindow_ShouldRenderShellNavigation()
    {
        var navItem = WaitForDescendantByAutomationId("NavItem_overview");

        Assert.That(navItem, Is.Not.Null,
            "Навигация оболочки должна содержать раздел 'Обзор' после запуска");
    }

    [Test]
    [Category(WindowInspection)]
    public void MainWindow_ShouldShowDashboard_WithTiles()
    {
        var streamChannelsTile = WaitForDescendantByAutomationId("DashboardTileTitle_stream-channels");
        var profilesTile = WaitForDescendantByAutomationId("DashboardTileTitle_broadcast-profiles");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamChannelsTile, Is.Not.Null, "Заголовок плитки «Эфир и каналы» должен быть в дереве UI");
            Assert.That(profilesTile, Is.Not.Null, "Заголовок плитки «Профили эфира» должен быть в дереве UI");
            Assert.That(Directory.Exists(Path.Combine(_session!.BaseDirectory, "WebView2")), Is.False,
                "Режим --ui-smoke не должен запускать браузеры чата и оверлея для тестового канала.");
        }
    }

    [Test]
    public void MultistreamTile_ShouldOpenTheSelectedPlatform()
    {
        var setup = WaitForDescendant(cf => cf.ByAutomationId("StreamChannelsSetupYouTube"));
        Assert.That(setup, Is.Not.Null, "Настройка YouTube должна быть доступна из плитки «Эфир и каналы» на Обзоре.");
        setup!.AsButton().Invoke();

        var enable = WaitForDescendant(cf => cf.ByAutomationId("MultistreamEnableYouTube"));
        var stepTabs = WaitForDescendant(cf => cf.ByAutomationId("MultistreamPlatformStepTabs"));
        var channelsTab = WaitForDescendant(cf => cf.ByAutomationId("MultistreamStepTabChannels"));
        Assert.Multiple(() =>
        {
            Assert.That(enable, Is.Not.Null, "Выключенный YouTube должен открывать вкладку «1. Доступ» с галкой «Включить YouTube».");
            Assert.That(stepTabs, Is.Not.Null, "Полоса вкладок шагов площадки должна отображаться.");
            Assert.That(channelsTab, Is.Not.Null, "Вкладка «3. Каналы» должна присутствовать в полосе шагов.");
        });

        channelsTab!.AsListBoxItem().Select();
        var platform = WaitForDescendant(cf => cf.ByAutomationId("MultistreamEditorPlatform"));
        var connectButton = WaitForDescendant(cf => cf.ByAutomationId("TitleBarConnectButton"));
        Assert.That(connectButton, Is.Not.Null, "В шапке должна быть кнопка подключения.");

        var titleBarBottom = connectButton!.BoundingRectangle.Bottom + 5;
        var titleBarButtons = _session!.MainWindow
            .FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
            .Where(button => button.BoundingRectangle.Bottom <= titleBarBottom)
            .Select(button => button.AutomationId)
            .ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(platform, Is.Not.Null, "После выбора вкладки «3. Каналы» редактор каналов YouTube должен отображаться.");
            Assert.That(platform?.Name, Is.EqualTo("Каналы YouTube"),
                "Вкладка «3. Каналы» должна открываться именно для YouTube.");
            Assert.That(titleBarButtons, Is.EqualTo(new[]
            {
                "TitleBarConnectButton",
                "RestartButton",
                "TitleBarMinimize",
                "TitleBarMaxRestore",
                "TitleBarClose",
            }), "Управление отдельными площадками больше не должно находиться в шапке.");
        }
    }

    [Test]
    public void NavigationRail_ShouldExposeChannelsAndProfilesWithoutSettingsStub()
    {
        InvokeButtonByAutomationId("SettingsButton");

        var searchBox = WaitForDescendantByAutomationId("SettingsSearchBox");
        Assert.That(searchBox, Is.Not.Null, "Поле поиска по разделам настроек должно отображаться.");
        Assert.That(_session!.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("SettingsSection_platforms")), Is.Null,
            "Пустая вкладка-заглушка «Площадки» должна быть удалена из «Настроек».");

        InvokeButtonByAutomationId("NavItem_multistream");

        var stepTabs = WaitForDescendant(cf => cf.ByAutomationId("MultistreamPlatformStepTabs"));
        var channelsTab = WaitForDescendant(cf => cf.ByAutomationId("MultistreamStepTabChannels"));
        Assert.Multiple(() =>
        {
            Assert.That(stepTabs, Is.Not.Null, "Раздел «Каналы и профили» должен открываться из левого меню с вкладками шагов.");
            Assert.That(channelsTab, Is.Not.Null, "Вкладка «3. Каналы» должна быть доступна.");
        });

        channelsTab!.AsListBoxItem().Select();
        var editor = WaitForDescendant(cf => cf.ByAutomationId("MultistreamEditorPlatform"));
        Assert.That(editor, Is.Not.Null, "Выбор вкладки «3. Каналы» должен открывать редактор каналов.");

        var automation = WaitForDescendant(cf => cf.ByAutomationId("MultistreamOpenAutomation"));
        Assert.That(automation, Is.Not.Null, "Пункт «Профили и автоматика» должен быть доступен в боковом списке.");
        automation!.AsButton().Invoke();

        var section = WaitForDescendant(cf => cf.ByAutomationId("MultistreamAutomationSection"));
        var profilesTab = WaitForDescendant(cf => cf.ByAutomationId("MultistreamAutoTabProfiles"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section, Is.Not.Null, "Должна открываться рабочая область «Профили и автоматика».");
            Assert.That(profilesTab, Is.Not.Null, "Во вкладках автоматики должна быть вкладка «Профили трансляции».");
        }
    }

    private void InvokeButtonByAutomationId(string automationId)
    {
        var button = WaitForDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId(automationId)));
        Assert.That(button, Is.Not.Null, $"Кнопка «{automationId}» должна быть доступна.");
        button!.AsButton().Invoke();
    }

    private AutomationElement? WaitForDescendantByAutomationId(string automationId) =>
        WaitForDescendant(cf => cf.ByAutomationId(automationId));

    private AutomationElement? WaitForDescendant(Func<ConditionFactory, ConditionBase> condition)
    {
        var deadline = DateTime.UtcNow + ContentAppearTimeout;

        while (DateTime.UtcNow < deadline)
        {
            var match = _session!.MainWindow.FindFirstDescendant(condition);
            if (match is not null)
            {
                return match;
            }

            Thread.Sleep(150);
        }

        return null;
    }
}

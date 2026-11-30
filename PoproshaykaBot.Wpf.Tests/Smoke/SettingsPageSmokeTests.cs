using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;

namespace PoproshaykaBot.Wpf.Tests.Smoke;

[TestFixture]
[NonParallelizable]
[Category("Smoke")]
public sealed class SettingsPageSmokeTests
{
    private static readonly TimeSpan UiAppearTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ScrollSettleTimeout = TimeSpan.FromSeconds(5);

    private SmokeTestSession? _session;

    [SetUp]
    public void Setup()
    {
        _session = SmokeTestSession.Launch(new() { SeedConfiguredSettings = true });
    }

    [TearDown]
    public void TearDown()
    {
        _session?.Dispose();
        _session = null;
    }

    [Test]
    public void SettingsRail_SubItemClick_ScrollsCardToTargetBlock()
    {
        var settingsButton = WaitForDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId("SettingsButton")));
        Assert.That(settingsButton, Is.Not.Null, "Кнопка «Настройки» должна быть доступна.");
        settingsButton!.AsButton().Invoke();

        var basicSection = WaitForDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId("SettingsSection_basic")));
        Assert.That(basicSection, Is.Not.Null, "Раздел настроек «Основные» должен отображаться в рейле.");

        var messagesSubItem = WaitForDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId("SettingsSubsection_basic_messages")));
        Assert.That(messagesSubItem, Is.Not.Null, "Подпункт «Шаблоны сообщений» должен быть виден в рейле.");

        var sectionScroll = WaitForDescendant(cf => cf.ByAutomationId("SettingsSectionScroll"));
        Assert.That(sectionScroll, Is.Not.Null, "Контейнер прокрутки разделов настроек должен быть доступен.");

        var messagesHeader = WaitForDescendant(cf => cf.ByAutomationId("SettingsBlockHeader_basic/messages"));
        Assert.That(messagesHeader, Is.Not.Null, "Заголовок блока «Шаблоны сообщений» должен присутствовать в карточке.");

        var scrollPattern = sectionScroll!.Patterns.Scroll.Pattern;
        if (!scrollPattern.VerticallyScrollable.Value && _session!.MainWindow.Patterns.Transform.IsSupported)
        {
            _session.MainWindow.Patterns.Transform.Pattern.Resize(100, 100);
            WaitUntil(() => scrollPattern.VerticallyScrollable.Value);
        }

        Assert.That(scrollPattern.VerticallyScrollable.Value, Is.True,
            "Карточка раздела «Основные» должна иметь вертикальную прокрутку.");

        var scrollPercentBefore = scrollPattern.VerticalScrollPercent.Value;
        Assert.That(scrollPercentBefore, Is.LessThan(70),
            "До нажатия подпункта «Шаблоны сообщений» прокрутка не должна уже стоять в конце раздела.");

        var scrollBounds = sectionScroll.BoundingRectangle;
        var headerBefore = messagesHeader!.BoundingRectangle;

        messagesSubItem!.AsButton().Invoke();

        var (scrollPercentAfter, headerAfter, contentBottomAfter) = WaitForScrollSettled(
            scrollPattern,
            sectionScroll,
            scrollBounds,
            messagesHeader,
            headerBefore);

        var reachedHeaderTop = headerAfter.Top >= scrollBounds.Top - 5
            && headerAfter.Top - scrollBounds.Top <= 35;
        var reachedBottomWithWholeRemainderVisible = scrollPercentAfter >= 99.0
            && headerAfter.Top >= scrollBounds.Top - 5
            && contentBottomAfter <= scrollBounds.Bottom + 5;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scrollPercentAfter, Is.GreaterThan(scrollPercentBefore + 20),
                "После нажатия подпункта «Шаблоны сообщений» прокрутка должна заметно сдвинуться вниз.");
            Assert.That(scrollPercentAfter, Is.GreaterThan(50),
                "После нажатия подпункта «Шаблоны сообщений» процент прокрутки должен быть существенно больше нуля.");
            Assert.That(headerAfter.Top, Is.LessThan(headerBefore.Top - 30),
                "Заголовок блока «Шаблоны сообщений» должен сдвинуться вверх вместе с содержимым карточки.");
            Assert.That(headerAfter.Bottom, Is.LessThanOrEqualTo(scrollBounds.Bottom + 5),
                "Заголовок целевого блока должен оказаться в видимой области скроллера.");
            Assert.That(reachedHeaderTop || reachedBottomWithWholeRemainderVisible, Is.True,
                $"Прокрутка должна встать на целевой блок (отступ заголовка от верха скроллера: {headerAfter.Top - scrollBounds.Top}, низ содержимого: {contentBottomAfter}, низ скроллера: {scrollBounds.Bottom}, процент прокрутки: {scrollPercentAfter:F1}%).");
        }
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + ScrollSettleTimeout;

        while (DateTime.UtcNow < deadline && !condition())
        {
            SpinWait.SpinUntil(static () => false, 100);
        }
    }

    private static (double ScrollPercent, System.Drawing.Rectangle HeaderBounds, int ContentBottom) WaitForScrollSettled(
        FlaUI.Core.Patterns.IScrollPattern scrollPattern,
        AutomationElement sectionScroll,
        System.Drawing.Rectangle scrollBounds,
        AutomationElement headerElement,
        System.Drawing.Rectangle headerBefore)
    {
        var deadline = DateTime.UtcNow + ScrollSettleTimeout;

        while (true)
        {
            var scrollPercent = scrollPattern.VerticalScrollPercent.Value;
            var headerBounds = headerElement.BoundingRectangle;
            var contentBottom = GetMaxButtonBottom(sectionScroll, headerBounds.Bottom);

            var movedToTarget = headerBounds.Top < headerBefore.Top - 30
                && headerBounds.Top >= scrollBounds.Top - 5
                && (headerBounds.Top - scrollBounds.Top <= 35
                    || (scrollPercent >= 99.0 && contentBottom <= scrollBounds.Bottom + 5));

            if (movedToTarget || DateTime.UtcNow >= deadline)
            {
                return (scrollPercent, headerBounds, contentBottom);
            }

            SpinWait.SpinUntil(static () => false, 100);
        }
    }

    private static int GetMaxButtonBottom(AutomationElement container, int fallbackBottom)
    {
        var buttons = container.FindAllDescendants(cf => cf.ByControlType(ControlType.Button));
        return buttons.Length > 0
            ? buttons.Max(button => button.BoundingRectangle.Bottom)
            : fallbackBottom;
    }

    private AutomationElement? WaitForDescendant(Func<ConditionFactory, ConditionBase> condition)
    {
        var deadline = DateTime.UtcNow + UiAppearTimeout;

        while (DateTime.UtcNow < deadline)
        {
            var match = _session!.MainWindow.FindFirstDescendant(condition);

            if (match is not null)
            {
                return match;
            }

            SpinWait.SpinUntil(static () => false, 150);
        }

        return null;
    }
}

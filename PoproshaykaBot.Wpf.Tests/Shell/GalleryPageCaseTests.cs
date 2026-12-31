using KeepShell.Services.Modal;
using KeepShell.Updates.Wpf;
using Microsoft.Extensions.DependencyInjection;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Tests.Settings;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Migration;
using PoproshaykaBot.Wpf.ViewModels.Settings;

namespace PoproshaykaBot.Wpf.Tests.Shell;

[TestFixture]
public class GalleryPageCaseTests
{
    [OneTimeSetUp]
    public void RegisterPackUris() => KeepShell.Testing.PackScheme.Ensure();

    [Test]
    public async Task При_возврате_каталога_карточки_сразу_читают_исходные_каналы_и_аккаунты()
    {
        await using var harness = new MultistreamSettingsTestSupport.TestHarness();
        using var services = CreateServices(harness);
        harness.Page.OnEnter();
        harness.Status.SetPageOnScreen(true);

        (string?, string?, string?, string?) ReadChannels() => (
            harness.Manager.Current.Twitch.ClientId,
            harness.AccountsStore.LoadBot().UserId,
            harness.YouTubeSettingsStore.Load().Channel,
            harness.YouTubeAccountsStore.LoadBroadcaster().ChannelId);

        var original = ReadChannels();
        var atCatalogChange = original;
        harness.CatalogStore.Changed += (_, _) => atCatalogChange = ReadChannels();
        var restore = GalleryFixtures.ApplyMultistreamCase(services, harness.Page, SectionKeys.MultistreamYouTubeError);
        Assert.That(atCatalogChange, Is.Not.EqualTo(original));

        restore();

        Assert.That(atCatalogChange, Is.EqualTo(original), "Следующий кадр снимается до тика таймера карточек");
    }

    [TestCase(SectionKeys.MultistreamYouTubeError)]
    [TestCase(SectionKeys.MultistreamYouTubeStep3Multi)]
    public async Task Статусы_каналов_сохраняются_при_обновлении_только_в_своём_кадре(string key)
    {
        await using var harness = new MultistreamSettingsTestSupport.TestHarness();
        using var services = CreateServices(harness);
        harness.Page.OnEnter();
        harness.Status.SetPageOnScreen(true);
        var timer = harness.Dispatcher.Timers.Single(t => t.IsRunning);
        var restore = GalleryFixtures.ApplyMultistreamCase(services, harness.Page, key);
        var expected = harness.Catalog.VisibleChannels.Select(c => c.RuntimeStatus).ToArray();
        Assert.That(expected.Select(s => s.BroadcastText), Does.Contain("В эфире · 3 зр."));

        timer.Tick();

        Assert.That(harness.Catalog.VisibleChannels.Select(c => c.RuntimeStatus), Is.EqualTo(expected));
        restore();
        var restoreNext = GalleryFixtures.ApplyMultistreamCase(services, harness.Page, SectionKeys.MultistreamYouTubeStep2);
        timer.Tick();
        Assert.That(harness.Catalog.VisibleChannels.Single().RuntimeStatus, Is.Not.EqualTo(expected[0]));
        restoreNext();
    }

    private static ServiceProvider CreateServices(MultistreamSettingsTestSupport.TestHarness harness) =>
        new ServiceCollection()
            .AddSingleton(harness.Manager)
            .AddSingleton(harness.CatalogStore)
            .AddSingleton(harness.AccountsStore)
            .AddSingleton(harness.YouTubeSettingsStore)
            .AddSingleton(harness.YouTubeAccountsStore)
            .BuildServiceProvider();

    [Test]
    public void Кейс_с_выбранной_строкой_распознаётся_только_у_своих_страниц()
    {
        var requested = string.Join(',', SectionKeys.Users, SectionKeys.UsersSelected, SectionKeys.StreamsSelected, "logs:selected");
        var arguments = GalleryHost.Parse(["--pages", requested], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Pages,
                Is.EqualTo(new[] { SectionKeys.Users, SectionKeys.UsersSelected, SectionKeys.StreamsSelected }),
                "Кейсы с выбранной строкой должны проходить разбор наравне со страницами");
            Assert.That(arguments.Unknown, Is.EqualTo(new[] { "logs:selected" }),
                "Суффикс :selected у страницы без выбора строки должен уходить в нераспознанное");
        }
    }

    [Test]
    public void Кейсы_страницы_команд_разводят_инспектор_с_параметрами_и_без_них()
    {
        var requested = string.Join(',', SectionKeys.CommandsSelected, SectionKeys.CommandsParams, "users:params");
        var arguments = GalleryHost.Parse(["--pages", requested], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Pages, Is.EqualTo(new[] { SectionKeys.CommandsSelected, SectionKeys.CommandsParams }));
            Assert.That(arguments.Unknown, Is.EqualTo(new[] { "users:params" }),
                "Суффикс :params есть только у страницы «Команды»");

            Assert.That(SectionKeys.PageOf(SectionKeys.CommandsParams), Is.EqualTo(SectionKeys.Commands));
            Assert.That(SectionKeys.PageOf(SectionKeys.CommandsSelected), Is.EqualTo(SectionKeys.Commands));
        }
    }

    [Test]
    public void Кейсы_плитки_OBS_снимаются_на_обзоре_с_подложенным_состоянием()
    {
        var requested = string.Join(',', SectionKeys.OverviewObs, SectionKeys.OverviewObsFull, "users:obs");
        var arguments = GalleryHost.Parse(["--pages", requested], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Pages, Is.EqualTo(new[] { SectionKeys.OverviewObs, SectionKeys.OverviewObsFull }));
            Assert.That(arguments.Unknown, Is.EqualTo(new[] { "users:obs" }));
            Assert.That(SectionKeys.PageOf(SectionKeys.OverviewObsFull), Is.EqualTo(SectionKeys.Overview));
            Assert.That(GalleryObs.Find(SectionKeys.OverviewObs)?.AudioSources, Has.Count.EqualTo(1));
            Assert.That(GalleryObs.Find(SectionKeys.OverviewObsFull)?.AudioSources, Has.Count.EqualTo(5));
        }
    }

    [Test]
    public void Кейс_карточек_распознаётся_только_у_истории_стримов()
    {
        var requested = string.Join(',', SectionKeys.StreamsCards, "users:cards");
        var arguments = GalleryHost.Parse(["--pages", requested], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Pages, Is.EqualTo(new[] { SectionKeys.StreamsCards }));
            Assert.That(arguments.Unknown, Is.EqualTo(new[] { "users:cards" }));
            Assert.That(SectionKeys.PageOf(SectionKeys.StreamsCards), Is.EqualTo(SectionKeys.Streams));
        }
    }

    [Test]
    public void Кейсы_пустого_чата_YouTube_и_готовой_настройки_площадки_распознаются()
    {
        var requested = string.Join(',', SectionKeys.OverviewYouTubeEmpty, SectionKeys.MultistreamReady);
        var arguments = GalleryHost.Parse(["--pages", requested], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Pages, Is.EqualTo(new[] { SectionKeys.OverviewYouTubeEmpty, SectionKeys.MultistreamReady }));
            Assert.That(arguments.Unknown, Is.Empty);
            Assert.That(SectionKeys.PageOf(SectionKeys.OverviewYouTubeEmpty), Is.EqualTo(SectionKeys.Overview));
            Assert.That(SectionKeys.PageOf(SectionKeys.MultistreamReady), Is.EqualTo(SectionKeys.Multistream));
        }
    }

    [Test]
    public void Кейсы_компактного_и_широкого_пресетов_обзора_распознаются()
    {
        var requested = string.Join(',',
            SectionKeys.OverviewCompact,
            SectionKeys.OverviewCompactTrial,
            SectionKeys.OverviewWide);
        var arguments = GalleryHost.Parse(["--pages", requested], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Pages, Is.EqualTo(new[]
            {
                SectionKeys.OverviewCompact,
                SectionKeys.OverviewCompactTrial,
                SectionKeys.OverviewWide,
            }));
            Assert.That(arguments.Unknown, Is.Empty);
            Assert.That(SectionKeys.PageOf(SectionKeys.OverviewCompact), Is.EqualTo(SectionKeys.Overview));
            Assert.That(SectionKeys.PageOf(SectionKeys.OverviewCompactTrial), Is.EqualTo(SectionKeys.Overview));
            Assert.That(SectionKeys.PageOf(SectionKeys.OverviewWide), Is.EqualTo(SectionKeys.Overview));
        }
    }

    [Test]
    public void Пресет_full_разворачивается_во_всю_матрицу_без_неизвестных_ключей()
    {
        var arguments = GalleryHost.Parse(["--pages", SectionKeys.FullPreset], "gallery-out");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arguments.Unknown, Is.Empty);
            Assert.That(arguments.Pages, Is.EqualTo(SectionKeys.Full));
            Assert.That(SectionKeys.All, Has.Count.EqualTo(9),
                "Набор по умолчанию SectionKeys.All должен оставаться компактным");
        }
    }

    [Test]
    public void Все_разделы_оболочки_и_все_11_разделов_настроек_покрыты_в_Canonical_и_Full()
    {
        var contributorCount = typeof(ISettingsSectionContributor).Assembly
            .GetTypes()
            .Count(type => !type.IsAbstract
                && !type.IsInterface
                && typeof(ISettingsSectionContributor).IsAssignableFrom(type));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contributorCount, Is.EqualTo(SectionKeys.SettingsSectionKeys.Count + 3),
                "Число контрибьюторов настроек (11 разделов настроек + 3 перенесённых в мультистрим) изменилось – обновите SectionKeys.SettingsSectionKeys");

            foreach (var root in SectionKeys.All)
            {
                Assert.That(SectionKeys.Full, Contains.Item(root));
                var parsed = GalleryHost.Parse(["--pages", root], "gallery-out");
                Assert.That(parsed.Unknown, Is.Empty, $"Раздел оболочки {root} не распознан");
            }

            foreach (var section in SectionKeys.SettingsSectionKeys)
            {
                var key = $"{SectionKeys.Settings}:{section}";
                Assert.That(SectionKeys.SettingsSections, Contains.Item(key));
                Assert.That(SectionKeys.Full, Contains.Item(key));
                Assert.That(SectionKeys.PageOf(key), Is.EqualTo(SectionKeys.Settings));
                Assert.That(SectionKeys.TryGetSettingsSection(key, out var extracted), Is.True);
                Assert.That(extracted, Is.EqualTo(section));

                var parsed = GalleryHost.Parse(["--pages", key], "gallery-out");
                Assert.That(parsed.Unknown, Is.Empty, $"Раздел настроек {key} не распознан");
                Assert.That(parsed.Pages, Is.EqualTo(new[] { key }));
            }
        }
    }

    [Test]
    public void Все_шаги_и_вкладки_мультистрима_и_остальные_режимы_покрыты_в_Canonical_и_Full()
    {
        var platformStepCases = new Dictionary<MultistreamPlatformStep, string[]>
        {
            [MultistreamPlatformStep.Access] = [SectionKeys.MultistreamTwitchStep1, SectionKeys.MultistreamYouTubeStep1],
            [MultistreamPlatformStep.Accounts] = [SectionKeys.MultistreamTwitchStep2, SectionKeys.MultistreamYouTubeStep2],
            [MultistreamPlatformStep.Channels] = [SectionKeys.MultistreamTwitchStep3, SectionKeys.MultistreamYouTubeStep3Multi],
            [MultistreamPlatformStep.Settings] = [SectionKeys.MultistreamTwitchSettings, SectionKeys.MultistreamYouTubeSettings],
        };

        var automationTabCases = new Dictionary<MultistreamAutomationTab, string>
        {
            [MultistreamAutomationTab.Profiles] = SectionKeys.MultistreamAutomationProfiles,
            [MultistreamAutomationTab.Automation] = SectionKeys.MultistreamAutomationRules,
            [MultistreamAutomationTab.Groups] = SectionKeys.MultistreamAutomationGroups,
        };

        using (Assert.EnterMultipleScope())
        {
            foreach (var step in Enum.GetValues<MultistreamPlatformStep>().Where(static s => s != MultistreamPlatformStep.None))
            {
                Assert.That(platformStepCases, Contains.Key(step));
                foreach (var key in platformStepCases[step])
                {
                    Assert.That(SectionKeys.Full, Contains.Item(key));
                    Assert.That(SectionKeys.PageOf(key), Is.EqualTo(SectionKeys.Multistream));
                    Assert.That(GalleryHost.Parse(["--pages", key], "gallery-out").Unknown, Is.Empty);
                }
            }

            foreach (var tab in Enum.GetValues<MultistreamAutomationTab>())
            {
                Assert.That(automationTabCases, Contains.Key(tab));
                var key = automationTabCases[tab];
                Assert.That(SectionKeys.Full, Contains.Item(key));
                Assert.That(SectionKeys.PageOf(key), Is.EqualTo(SectionKeys.Multistream));
                Assert.That(GalleryHost.Parse(["--pages", key], "gallery-out").Unknown, Is.Empty);
            }

            foreach (var extra in new[] { SectionKeys.MultistreamYouTubeError, SectionKeys.BotMessages, SectionKeys.BotBroadcastEditor, SectionKeys.OverviewRailChats })
            {
                Assert.That(SectionKeys.Full, Contains.Item(extra));
                Assert.That(GalleryHost.Parse(["--pages", extra], "gallery-out").Unknown, Is.Empty);
            }

            Assert.That(SectionKeys.PageOf(SectionKeys.OverviewRailChats), Is.EqualTo(SectionKeys.Overview));
            Assert.That(SectionKeys.PageOf(SectionKeys.BotMessages), Is.EqualTo(SectionKeys.Bot));
            Assert.That(SectionKeys.PageOf(SectionKeys.BotBroadcastEditor), Is.EqualTo(SectionKeys.Bot));
        }
    }

    [Test]
    public void Все_модальные_диалоги_покрыты_в_GalleryDialogs_и_Full()
    {
        var requiredDialogTypes = typeof(GalleryDialogs).Assembly
            .GetTypes()
            .Where(type => !type.IsAbstract
                && !type.IsInterface
                && type.Namespace == "PoproshaykaBot.Wpf.ViewModels.Dialogs"
                && typeof(IDialogViewModel).IsAssignableFrom(type))
            .Concat([typeof(FirstRunStartViewModel), typeof(UpdateDetailsDialogViewModel)])
            .Distinct()
            .ToArray();

        var coveredTypes = GalleryDialogs.All.Select(static dialog => dialog.ViewModelType).ToHashSet();

        using (Assert.EnterMultipleScope())
        {
            foreach (var dialogType in requiredDialogTypes)
            {
                Assert.That(coveredTypes, Contains.Item(dialogType),
                    $"Модальный диалог {dialogType.Name} отсутствует в GalleryDialogs.All");
            }

            foreach (var item in GalleryDialogs.All)
            {
                Assert.That(SectionKeys.Full, Contains.Item(item.Key), $"Диалог {item.Key} отсутствует в SectionKeys.Full");

                var parsed = GalleryHost.Parse(["--pages", item.Key], "gallery-out");
                Assert.That(parsed.Unknown, Is.Empty, $"Диалог {item.Key} не распознан");
                Assert.That(parsed.Pages, Is.EqualTo(new[] { item.Key }));
            }
        }
    }
}

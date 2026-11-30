using KeepShell.Bootstrap;
using KeepShell.Services;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using KeepShell.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Dashboard;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Onboarding;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using System.IO;
using System.Reflection;

namespace PoproshaykaBot.Wpf.Tests.Shell;

[TestFixture]
public sealed class ShellViewModelTests
{
    [Test]
    public async Task ToggleConnect_DuringAutoConnectGraceWindow_DoesNotCancelConnection()
    {
        var time = new ManualTimeProvider();
        using var harness = CreateHarness(time);

        await harness.Bus.PublishAsync(new BotLifecyclePhaseChanged(BotLifecyclePhase.Connecting));

        Assert.That(harness.Shell.Phase, Is.EqualTo(BotLifecyclePhase.Connecting));

        time.Advance(TimeSpan.FromMilliseconds(500));
        await harness.Shell.ToggleConnectCommand.ExecuteAsync(null);

        Assert.That(harness.Connection.CancelCount, Is.Zero,
            "Клик по кнопке подключения в первые ~1 с после авто-подключения не должен отменять соединение.");

        time.Advance(TimeSpan.FromMilliseconds(500));
        await harness.Shell.ToggleConnectCommand.ExecuteAsync(null);

        Assert.That(harness.Connection.CancelCount, Is.EqualTo(1),
            "После истечения окна защиты кнопка должна штатно отменять подключение.");
    }

    [Test]
    public async Task ToggleConnect_AfterManualConnect_CancelsImmediately()
    {
        var time = new ManualTimeProvider();
        using var harness = CreateHarness(time);

        await harness.Shell.ToggleConnectCommand.ExecuteAsync(null);
        Assert.That(harness.Connection.StartCount, Is.EqualTo(1));

        await harness.Bus.PublishAsync(new BotLifecyclePhaseChanged(BotLifecyclePhase.Connecting));

        time.Advance(TimeSpan.FromMilliseconds(100));
        await harness.Shell.ToggleConnectCommand.ExecuteAsync(null);

        Assert.That(harness.Connection.CancelCount, Is.EqualTo(1),
            "Ручной запуск подключения не включает окно защиты от случайной отмены.");
    }

    [Test]
    public void UpdateAutoNavCollapse_BelowThreshold_CollapsesTemporarilyWithoutOverwritingPreferences()
    {
        var time = new ManualTimeProvider();
        using var harness = CreateHarness(time);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Shell.IsNavCollapsed, Is.False);
            Assert.That(harness.Preferences.NavCollapsed, Is.False);
        }

        harness.Shell.UpdateAutoNavCollapse(960, 1.0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Shell.IsNavCollapsed, Is.True);
            Assert.That(harness.Preferences.NavCollapsed, Is.False);
        }

        harness.Shell.UpdateAutoNavCollapse(1280, 1.0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Shell.IsNavCollapsed, Is.False);
            Assert.That(harness.Preferences.NavCollapsed, Is.False);
        }

        harness.Shell.UpdateAutoNavCollapse(1280, 1.5);
        Assert.That(harness.Shell.IsNavCollapsed, Is.True, "Порог автосворачивания должен масштабироваться по FontScale.");
        Assert.That(harness.Preferences.NavCollapsed, Is.False);

        harness.Shell.IsNavCollapsed = false;
        harness.Shell.IsNavCollapsed = true;
        Assert.That(harness.Preferences.NavCollapsed, Is.True);

        harness.Shell.UpdateAutoNavCollapse(1280, 1.0);
        Assert.That(harness.Shell.IsNavCollapsed, Is.True, "При расширении окна должно сохраняться ручное сворачивание пользователя.");
    }

    [Test]
    public void UpdateAutoNavCollapse_ManualExpandInNarrowWindow_PreservesSavedCollapsedPreference()
    {
        var time = new ManualTimeProvider();
        using var harness = CreateHarness(time);

        harness.Shell.IsNavCollapsed = true;
        Assert.That(harness.Preferences.NavCollapsed, Is.True);

        harness.Shell.UpdateAutoNavCollapse(960, 1.0);
        Assert.That(harness.Shell.IsNavCollapsed, Is.True);

        harness.Shell.IsNavCollapsed = false;
        Assert.That(harness.Preferences.NavCollapsed, Is.True,
            "Временное разворачивание меню в узком окне не должно сбрасывать сохранённое свёрнутое состояние.");

        harness.Shell.UpdateAutoNavCollapse(1280, 1.0);
        Assert.That(harness.Shell.IsNavCollapsed, Is.True);
    }

    private static ShellTestHarness CreateHarness(ManualTimeProvider time)
    {
        var dir = Directory.CreateTempSubdirectory("poproshayka-shell-");
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(dir.FullName, "settings.json"));
        var accounts = new AccountsStore(filePath: Path.Combine(dir.FullName, "accounts.json"));
        var server = new KestrelHttpServer(null!, settingsManager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var uiSettings = new MemorySettings();
        var dispatcher = new ManualUiDispatcher();
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
        var windows = DispatchProxy.Create<IMainWindowController, InertProxy>();
        var shellLauncher = DispatchProxy.Create<IShellLauncher, InertProxy>();
        var connection = new StubBotConnectionController();
        var settingsPage = new SettingsPageViewModel(
            [], settingsManager, server, bus, NullLogger<SettingsPageViewModel>.Instance, dialogs, uiSettings);
        var layoutStore = new DashboardLayoutStore(filePath: Path.Combine(dir.FullName, "layout.json"));
        var overview = new DashboardViewModel([], new DashboardLayoutCoordinator(layoutStore), time);
        var history = new BroadcastHistoryStore(null, Path.Combine(dir.FullName, "broadcasts.json"), Path.Combine(dir.FullName, "sessions.json"));
        var boxArt = new GameBoxArtProvider(new FakeBoxArtCache(), NullLogger<GameBoxArtProvider>.Instance);
        var historyPage = new StreamHistoryPageViewModel(history, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance), uiSettings, boxArt, bus);
        var update = new UpdateBannerViewModel(
            DispatchProxy.Create<IUpdateCoordinator, InertProxy>(),
            DispatchProxy.Create<IUpdateEnvironment, InertProxy>(),
            dialogs,
            NullLogger<UpdateBannerViewModel>.Instance,
            dispatcher,
            shellLauncher,
            windows);
        var onboarding = new OnboardingBannerViewModel(new OnboardingChecklist(settingsManager, accounts), bus);
        var debug = new DebugBannerViewModel(new TargetChannelProvider(
            settingsManager,
            new DebugChannelStore(filePath: Path.Combine(dir.FullName, "debug.json")),
            DebugChannelOverride.None));
        var preferences = new ShellPreferences(uiSettings);

        var shell = new ShellViewModel(
            new KeepShell.ViewModels.ModalHostViewModel(dispatcher),
            overview,
            settingsPage,
            null!,
            historyPage,
            null!,
            null!,
            null!,
            null!,
            preferences,
            connection,
            bus,
            NullLogger<ShellViewModel>.Instance,
            dialogs,
            update,
            onboarding,
            debug,
            null!,
            null!,
            uiSettings,
            dispatcher,
            new FakeUnsavedChangesPrompt(),
            windows,
            timeProvider: time);

        return new(dir, bus, connection, overview, historyPage, update, onboarding, preferences, shell);
    }

    private sealed class ShellTestHarness(
        DirectoryInfo dir,
        InMemoryEventBus bus,
        StubBotConnectionController connection,
        DashboardViewModel overview,
        StreamHistoryPageViewModel historyPage,
        UpdateBannerViewModel update,
        OnboardingBannerViewModel onboarding,
        ShellPreferences preferences,
        ShellViewModel shell) : IDisposable
    {
        public InMemoryEventBus Bus { get; } = bus;

        public StubBotConnectionController Connection { get; } = connection;

        public ShellPreferences Preferences { get; } = preferences;

        public ShellViewModel Shell { get; } = shell;

        public void Dispose()
        {
            Shell.Dispose();
            onboarding.Dispose();
            update.Dispose();
            historyPage.Dispose();
            overview.Dispose();
            dir.Delete(recursive: true);
        }
    }

    private sealed class StubBotConnectionController : IBotConnectionController
    {
        public bool IsBusy => CurrentPhase is BotLifecyclePhase.Connecting or BotLifecyclePhase.Disconnecting;

        public BotLifecyclePhase CurrentPhase { get; set; } = BotLifecyclePhase.Idle;

        public int StartCount { get; private set; }

        public int CancelCount { get; private set; }

        public bool IsPlatformBusy(StreamingPlatform platform) => false;

        public BotLifecyclePhase GetPhase(StreamingPlatform platform) => CurrentPhase;

        public void StartConnection()
        {
            StartCount++;
            CurrentPhase = BotLifecyclePhase.Connecting;
        }

        public void StartConnection(StreamingPlatform platform) => StartConnection();

        public void CancelConnection()
        {
            CancelCount++;
            CurrentPhase = BotLifecyclePhase.Cancelled;
        }

        public void CancelConnection(StreamingPlatform platform) => CancelConnection();

        public Task WaitForConnectionAsync() => Task.CompletedTask;

        public Task WaitForConnectionAsync(StreamingPlatform platform) => Task.CompletedTask;

        public Task StopAsync(BotStopMode mode = BotStopMode.Graceful) => Task.CompletedTask;

        public Task StopAsync(StreamingPlatform platform, BotStopMode mode = BotStopMode.Graceful) => Task.CompletedTask;
    }

    private class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType;
            if (returnType is null || returnType == typeof(void))
            {
                return null;
            }

            if (returnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (returnType == typeof(Task<bool>))
            {
                return Task.FromResult(false);
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }
}

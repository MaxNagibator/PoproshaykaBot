using KeepShell.Services;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using System.IO;
using System.Reflection;

namespace PoproshaykaBot.Wpf.Tests.Settings;

[TestFixture]
public sealed class ObsChatSettingsSectionTests
{
    private DirectoryInfo _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("obs-chat-settings-section");
    }

    [TearDown]
    public void TearDown()
    {
        _directory.Delete(recursive: true);
    }

    [Test]
    public void OverlayThemeOptions_ContainsClassicAndFlow()
    {
        var vm = CreateViewModel(out _, out _);

        Assert.That(vm.OverlayThemeOptions, Is.EqualTo(
        [
            new OverlayThemeOption(ObsOverlayTheme.Classic, "Классический"),
            new OverlayThemeOption(ObsOverlayTheme.Flow, "Обтекаемый (Flow)"),
        ]));
    }

    [Test]
    public void LoadFrom_NormalizesNullAndUnknownToClassic_AndPreservesFlow()
    {
        var vm = CreateViewModel(out _, out _);

        vm.LoadFrom(new() { OverlayTheme = null! });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Classic));
            Assert.That(vm.IsFlowTheme, Is.False);
        }

        vm.LoadFrom(new() { OverlayTheme = "neon" });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Classic));
            Assert.That(vm.IsFlowTheme, Is.False);
        }

        vm.LoadFrom(new() { OverlayTheme = "  FLOW  " });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Flow));
            Assert.That(vm.IsFlowTheme, Is.True);
        }
    }

    [Test]
    public void ApplyTo_AndSave_RoundTripOverlayTheme()
    {
        var vm = CreateViewModel(out var obsChatStore, out _);

        vm.OverlayTheme = ObsOverlayTheme.Flow;

        var target = new ObsChatSettings();
        vm.ApplyTo(target);
        vm.Save();
        var reloaded = obsChatStore.Load();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(target.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Flow));
            Assert.That(reloaded.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Flow));
        }
    }

    [Test]
    public void ResetAllCommand_ResetsOverlayThemeToClassic()
    {
        var vm = CreateViewModel(out _, out _);
        vm.LoadFrom(new() { OverlayTheme = ObsOverlayTheme.Flow });
        Assert.That(vm.IsFlowTheme, Is.True);

        vm.ResetAllCommand.Execute(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Classic));
            Assert.That(vm.IsFlowTheme, Is.False);
        }
    }

    [Test]
    public void IsFlowTheme_TracksOverlayTheme_AndRaisesPropertyChanged()
    {
        var vm = CreateViewModel(out _, out _);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.OverlayTheme = ObsOverlayTheme.Flow;
        var isFlowAfterSet = vm.IsFlowTheme;

        vm.OverlayTheme = ObsOverlayTheme.Classic;
        var isFlowAfterReset = vm.IsFlowTheme;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isFlowAfterSet, Is.True);
            Assert.That(isFlowAfterReset, Is.False);
            Assert.That(changed.Count(name => name == nameof(ObsChatSettingsSectionViewModel.IsFlowTheme)), Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Contributor_DirtyTrackingAndSave_HandleOverlayTheme_AndExposeSearchKeywords()
    {
        var vm = CreateViewModel(out var obsChatStore, out var settingsManager);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
        var kestrel = new KestrelHttpServer(null!, settingsManager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var obsIntegration = new ObsIntegrationSectionViewModel(null!, settingsManager, NullLogger<ObsIntegrationSectionViewModel>.Instance, dialogs, null!);
        var obsIntegrationStore = new ObsIntegrationStore(bus, null, Path.Combine(_directory.FullName, "obs-integration.json"));
        var contributor = new ObsSettingsSectionContributor(
            obsIntegration,
            vm,
            new(kestrel, dialogs, null!),
            obsIntegrationStore,
            obsChatStore,
            dialogs);

        var session = new SettingsSessionState { Settings = settingsManager.Current };
        contributor.Load(session);

        var dirtyCount = 0;
        using var sub = contributor.SubscribeDirty(session, () => dirtyCount++, () => { });

        vm.OverlayTheme = ObsOverlayTheme.Flow;
        contributor.BeginSave(settingsManager.Current);
        var outcome = await contributor.SaveAsync(settingsManager.Current, appSettingsWritten: true);
        var saved = obsChatStore.Load();
        var section = contributor.CreateSection();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dirtyCount, Is.EqualTo(1));
            Assert.That(outcome.Written, Is.True);
            Assert.That(saved.OverlayTheme, Is.EqualTo(ObsOverlayTheme.Flow));
            Assert.That(section.Matches(["тема"]), Is.True);
            Assert.That(section.Matches(["flow"]), Is.True);
            Assert.That(section.Matches(["обтекаемый"]), Is.True);
        }
    }

    [Test]
    public void PlatformBadgeModeOptions_ContainsAutoAlwaysAndHidden()
    {
        var vm = CreateViewModel(out _, out _);

        Assert.That(vm.PlatformBadgeModeOptions, Is.EqualTo(
        [
            new PlatformBadgeModeOption(ObsPlatformBadgeMode.Auto, "Авто (при мультистриме)"),
            new PlatformBadgeModeOption(ObsPlatformBadgeMode.Always, "Всегда показывать"),
            new PlatformBadgeModeOption(ObsPlatformBadgeMode.Hidden, "Скрыть"),
        ]));
    }

    [Test]
    public async Task PlatformBadgeMode_LoadEditDirtyApplyAndResetCycle()
    {
        var vm = CreateViewModel(out var obsChatStore, out var settingsManager);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
        var kestrel = new KestrelHttpServer(null!, settingsManager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var obsIntegration = new ObsIntegrationSectionViewModel(null!, settingsManager, NullLogger<ObsIntegrationSectionViewModel>.Instance, dialogs, null!);
        var obsIntegrationStore = new ObsIntegrationStore(bus, null, Path.Combine(_directory.FullName, "obs-integration.json"));
        var contributor = new ObsSettingsSectionContributor(
            obsIntegration,
            vm,
            new(kestrel, dialogs, null!),
            obsIntegrationStore,
            obsChatStore,
            dialogs);

        vm.LoadFrom(new() { PlatformBadgeMode = "unknown" });
        var normalizedUnknown = vm.PlatformBadgeMode;

        obsChatStore.Save(new() { PlatformBadgeMode = ObsPlatformBadgeMode.Always });

        var session = new SettingsSessionState { Settings = settingsManager.Current };
        contributor.Load(session);
        var loadedMode = vm.PlatformBadgeMode;

        var dirtyCount = 0;
        using var sub = contributor.SubscribeDirty(session, () => dirtyCount++, () => { });

        vm.PlatformBadgeMode = ObsPlatformBadgeMode.Hidden;
        var dirtyAfterEdit = dirtyCount;

        var target = new ObsChatSettings();
        vm.ApplyTo(target);
        contributor.BeginSave(settingsManager.Current);
        var outcome = await contributor.SaveAsync(settingsManager.Current, appSettingsWritten: true);
        var saved = obsChatStore.Load();

        vm.ResetAllCommand.Execute(null);
        var dirtyAfterReset = dirtyCount;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(normalizedUnknown, Is.EqualTo(ObsPlatformBadgeMode.Auto));
            Assert.That(loadedMode, Is.EqualTo(ObsPlatformBadgeMode.Always));
            Assert.That(dirtyAfterEdit, Is.EqualTo(1));
            Assert.That(target.PlatformBadgeMode, Is.EqualTo(ObsPlatformBadgeMode.Hidden));
            Assert.That(outcome.Written, Is.True);
            Assert.That(saved.PlatformBadgeMode, Is.EqualTo(ObsPlatformBadgeMode.Hidden));
            Assert.That(vm.PlatformBadgeMode, Is.EqualTo(ObsPlatformBadgeMode.Auto));
            Assert.That(dirtyAfterReset, Is.EqualTo(2));
        }
    }

    [Test]
    public void MessageImagesFromBot_LoadsAppliesSavesAndResets()
    {
        var vm = CreateViewModel(out var obsChatStore, out _);

        vm.LoadFrom(new() { MessageImageRoles = MessageImageSenderRoles.Broadcaster | MessageImageSenderRoles.Bot });
        var loadedBot = vm.MessageImagesFromBot;
        var loadedBroadcaster = vm.MessageImagesFromBroadcaster;

        vm.MessageImagesFromBot = false;
        var targetAfterUncheck = new ObsChatSettings();
        vm.ApplyTo(targetAfterUncheck);

        vm.MessageImagesFromBot = true;
        vm.Save();
        var reloaded = obsChatStore.Load();

        vm.ResetAllCommand.Execute(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loadedBot, Is.True);
            Assert.That(loadedBroadcaster, Is.True);
            Assert.That(targetAfterUncheck.MessageImageRoles.HasFlag(MessageImageSenderRoles.Bot), Is.False);
            Assert.That(reloaded.MessageImageRoles.HasFlag(MessageImageSenderRoles.Bot), Is.True);
            Assert.That(vm.MessageImagesFromBot, Is.False);
        }
    }

    [Test]
    public async Task SaveAsync_RefreshesConnectedObsSourcesNonBlockingly_AndShowsCalmHintWhenDisconnectedOrEmpty()
    {
        var vm = CreateViewModel(out var obsChatStore, out var settingsManager);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
        var kestrel = new KestrelHttpServer(null!, settingsManager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var obsClient = new StubObsWebSocketClient();
        var obsService = new PoproshaykaBot.Core.Obs.ObsIntegrationService(obsClient, settingsManager, NullLogger<PoproshaykaBot.Core.Obs.ObsIntegrationService>.Instance);
        var obsIntegration = new ObsIntegrationSectionViewModel(obsService, settingsManager, NullLogger<ObsIntegrationSectionViewModel>.Instance, dialogs, null!);
        var obsIntegrationStore = new ObsIntegrationStore(bus, null, Path.Combine(_directory.FullName, "obs-integration-cache.json"));
        obsIntegrationStore.Save(new() { Enabled = true, ChatRefreshSources = ["Chat Overlay"] });

        var contributor = new ObsSettingsSectionContributor(
            obsIntegration,
            vm,
            new(kestrel, dialogs, null!),
            obsIntegrationStore,
            obsChatStore,
            dialogs,
            obsService);

        var session = new SettingsSessionState { Settings = settingsManager.Current };
        contributor.Load(session);

        var dirtyCount = 0;
        using var sub = contributor.SubscribeDirty(session, () => dirtyCount++, () => { });
        Assert.That(vm.HasCacheRefreshHint, Is.True);
        Assert.That(dirtyCount, Is.Zero);

        vm.FontSize = 16;
        contributor.BeginSave(settingsManager.Current);
        await contributor.SaveAsync(settingsManager.Current, appSettingsWritten: true);
        Assert.That(vm.HasCacheRefreshHint, Is.True);
        Assert.That(obsClient.RefreshRequests, Is.Zero);

        await obsService.ConnectAsync(new() { Enabled = true }, CancellationToken.None);
        var pendingRefresh = new TaskCompletionSource<System.Text.Json.JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        obsClient.PendingRefresh = pendingRefresh.Task;

        vm.FontSize = 18;
        contributor.BeginSave(settingsManager.Current);
        var saveTask = contributor.SaveAsync(settingsManager.Current, appSettingsWritten: true);
        Assert.That(saveTask.IsCompleted, Is.True, "SaveAsync не должен ждать ответа OBS");
        await saveTask;
        Assert.That(obsClient.RefreshRequests, Is.EqualTo(1));

        pendingRefresh.SetException(new InvalidOperationException("raw obs failure"));
        await Task.Delay(30);
        Assert.That(vm.HasCacheRefreshHint, Is.True);
        Assert.That(vm.CacheRefreshHint, Does.Not.Contain("raw obs failure"));
    }

    [Test]
    public async Task SaveAsync_ShowsFailedCacheHint_OnPartialRefreshFailure_AndPreservesItAcrossStatusTextUpdate()
    {
        var vm = CreateViewModel(out var obsChatStore, out var settingsManager);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
        var kestrel = new KestrelHttpServer(null!, settingsManager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
        var obsClient = new StubObsWebSocketClient { FailOnRefreshIndex = 2 };
        var obsService = new PoproshaykaBot.Core.Obs.ObsIntegrationService(obsClient, settingsManager, NullLogger<PoproshaykaBot.Core.Obs.ObsIntegrationService>.Instance);
        var obsIntegration = new ObsIntegrationSectionViewModel(obsService, settingsManager, NullLogger<ObsIntegrationSectionViewModel>.Instance, dialogs, null!);
        var obsIntegrationStore = new ObsIntegrationStore(bus, null, Path.Combine(_directory.FullName, "obs-integration-partial.json"));
        obsIntegrationStore.Save(new() { Enabled = true, ChatRefreshSources = ["Chat 1", "Chat 2"] });

        await obsService.ConnectAsync(new() { Enabled = true }, CancellationToken.None);

        var contributor = new ObsSettingsSectionContributor(
            obsIntegration,
            vm,
            new(kestrel, dialogs, null!),
            obsIntegrationStore,
            obsChatStore,
            dialogs,
            obsService);

        var session = new SettingsSessionState { Settings = settingsManager.Current };
        contributor.Load(session);
        using var sub = contributor.SubscribeDirty(session, () => { }, () => { });

        vm.FontSize = 20;
        contributor.BeginSave(settingsManager.Current);
        await contributor.SaveAsync(settingsManager.Current, appSettingsWritten: true);
        await Task.Delay(30);

        Assert.Multiple(() =>
        {
            Assert.That(obsClient.RefreshRequests, Is.EqualTo(2));
            Assert.That(vm.HasCacheRefreshHint, Is.True);
            Assert.That(vm.CacheRefreshHint, Does.Contain("Не удалось автоматически обновить кэш"));
        });

        obsIntegration.StatusText = "Подключено";
        Assert.Multiple(() =>
        {
            Assert.That(vm.HasCacheRefreshHint, Is.True);
            Assert.That(vm.CacheRefreshHint, Does.Contain("Не удалось автоматически обновить кэш"));
        });
    }

    private sealed class StubObsWebSocketClient : PoproshaykaBot.Core.Obs.IObsWebSocketClient
    {
        public event EventHandler<PoproshaykaBot.Core.Obs.ObsWebSocketEventArgs>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; }
        public DateTimeOffset? LastExchangeAt { get; private set; }
        public DateTimeOffset? LastEventAt => null;
        public int RefreshRequests { get; private set; }
        public int? FailOnRefreshIndex { get; set; }
        public Task<System.Text.Json.JsonElement?>? PendingRefresh { get; set; }

        public Task<PoproshaykaBot.Core.Obs.ObsConnectionSnapshot> ConnectAsync(PoproshaykaBot.Core.Obs.ObsConnectionOptions options, CancellationToken cancellationToken)
        {
            IsConnected = true;
            return Task.FromResult(new PoproshaykaBot.Core.Obs.ObsConnectionSnapshot(true, "31.0.0", "5.5.2", null));
        }

        public Task DisconnectAsync(CancellationToken cancellationToken)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public Task<System.Text.Json.JsonElement?> SendRequestAsync(string requestType, object? requestData, CancellationToken cancellationToken)
        {
            if (string.Equals(requestType, "PressInputPropertiesButton", StringComparison.Ordinal))
            {
                RefreshRequests++;
                if (FailOnRefreshIndex == RefreshRequests)
                {
                    return Task.FromException<System.Text.Json.JsonElement?>(new InvalidOperationException("partial refresh error"));
                }

                if (PendingRefresh is { } pending)
                {
                    PendingRefresh = null;
                    return pending;
                }
            }

            LastExchangeAt = DateTimeOffset.UtcNow;
            return Task.FromResult<System.Text.Json.JsonElement?>(null);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private ObsChatSettingsSectionViewModel CreateViewModel(out ObsChatStore obsChatStore, out SettingsManager settingsManager)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_directory.FullName, "settings.json"));
        obsChatStore = new ObsChatStore(bus, null, Path.Combine(_directory.FullName, "obs-chat.json"));
        var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();

        return new(obsChatStore, settingsManager, dialogs, null!);
    }

    public class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod is not null
                && targetMethod.ReturnType != typeof(void)
                && targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}

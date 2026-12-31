using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;

using static PoproshaykaBot.Wpf.Tests.Channels.ChannelCatalogTestSupport;

namespace PoproshaykaBot.Wpf.Tests.Channels;

[TestFixture]
public sealed class ChannelCatalogRoutingTests : ChannelCatalogProfileTests
{
    [Test]
    public async Task ChannelsContributor_saves_switch_mode_preselected_next_and_preserves_live_active()
    {
        var catalog = new ChannelCatalogStore(null, Path.Combine(Root, "channels.json"));
        catalog.Mutate(s =>
        {
            s.Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_A", DisplayName = "Канал A", IsConfigured = true, MonitoringEnabled = true },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_B", DisplayName = "Канал B", IsConfigured = true, MonitoringEnabled = true },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_C", DisplayName = "Канал C", IsConfigured = true, MonitoringEnabled = true },
            ];
            s.Platforms =
            [
                new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_A", SwitchMode = ChannelSwitchMode.Manual },
            ];
        });

        var stats = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        using var catalogVm = new ChannelCatalogSettingsSectionViewModel(catalog, [new NullResolveAdapter(StreamingPlatform.YouTube)]);
        var groupsVm = new ChannelGroupsSettingsSectionViewModel(catalog, stats);
        var contributor = new ChannelsSettingsSectionContributor(catalogVm, groupsVm, catalog);

        contributor.Load(new SettingsSessionState { Settings = new() });
        using var dirtySub = contributor.SubscribeDirty(new SettingsSessionState { Settings = new() }, static () => { }, static () => { });
        catalogVm.SelectedPlatform = StreamingPlatform.YouTube;
        catalogVm.SelectedSwitchModeOption = catalogVm.SwitchModeOptions.First(o => o.Mode == ChannelSwitchMode.PreselectedNext);
        catalogVm.SelectedPreselectedNextOption = catalogVm.PreselectedNextOptions.First(o => o.ChannelId == "UC_B");

        catalog.Mutate(s =>
        {
            s.Platforms[0].ActiveChannelId = "UC_C";
        });

        var saved = await contributor.SaveAsync(new(), appSettingsWritten: true);
        Assert.Multiple(() =>
        {
            Assert.That(saved.Written, Is.True);
            var routing = catalog.GetPlatformSettings(StreamingPlatform.YouTube);
            Assert.That(routing.SwitchMode, Is.EqualTo(ChannelSwitchMode.PreselectedNext));
            Assert.That(routing.PreselectedNextChannelId, Is.EqualTo("UC_B"));
            Assert.That(routing.ActiveChannelId, Is.EqualTo("UC_C"));
        });
    }

    [Test]
    public async Task Catalog_transaction_keeps_name_edited_while_switch_probe_is_running()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = CreateSwitchCatalog(platform, hasReplacement: true);
        var probe = new TaskCompletionSource<ChannelLiveProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new NullResolveAdapter(platform, probe: _ => probe.Task);
        using var coordinator = CreateCatalogCoordinator(catalog, new(), new RecordingBroadcastLifecycle(), adapter);
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter],
            switchCoordinator: coordinator, uiDispatcher: new ManualUiDispatcher()) { SelectedPlatform = platform };
        editor.Load();
        var target = editor.VisibleChannels.Single(channel => channel.ChannelId == "b");

        var switching = target.MakeActiveCommand.ExecuteAsync(null);
        target.DisplayName = "Имя во время проверки";
        Assert.That(editor.HasPendingEdits, Is.True);
        probe.SetResult(new(false, true, null));
        await switching;

        Assert.Multiple(() =>
        {
            Assert.That(catalog.GetPlatformSettings(platform).ActiveChannelId, Is.EqualTo("b"));
            Assert.That(catalog.GetActiveChannel(platform)?.DisplayName == target.DisplayName || editor.HasPendingEdits,
                Is.True, "Имя должно быть на диске или в несохранённом черновике.");
        });
    }

    [Test]
    public async Task Catalog_transaction_switch_does_not_save_unverified_role()
    {
        const StreamingPlatform platform = StreamingPlatform.Twitch;
        var catalog = CreateSwitchCatalog(platform, hasReplacement: true);
        var accounts = new AccountsStore(filePath: Path.Combine(Root, "switch-accounts.json"));
        accounts.UpsertContext(PlatformAuthRole.Broadcaster, "streamer-context", "streamer",
            new() { UserId = "90", Login = "streamer", AccessToken = "token" });
        using var coordinator = CreateCatalogCoordinator(catalog, new(), new RecordingBroadcastLifecycle());
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, twitchAccountsStore: accounts,
            switchCoordinator: coordinator);
        editor.Load();
        var target = editor.VisibleChannels.Single(channel => channel.ChannelId == "b");
        var role = target.Roles.Single(candidate => candidate.Role == PlatformAuthRole.Bot);
        role.SelectedAccount = role.Accounts.Single(account => account.AccountId == "90");
        Assert.That(role.IsPendingVerification, Is.True);
        Assert.That(catalog.FindEntry(new(platform, "b"))?.BotAccountId, Is.Null);

        await target.MakeActiveCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(catalog.GetPlatformSettings(platform).ActiveChannelId, Is.EqualTo("b"));
            Assert.That(catalog.GetActiveChannel(platform)?.BotAccountId, Is.Null);
            Assert.That(role.IsPendingVerification, Is.True);
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Catalog_transaction_removes_active_channel_and_updates_routing_in_one_write(
        bool hasReplacement, bool blockFirstWrite)
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = CreateSwitchCatalog(platform, hasReplacement);
        var registry = new PlatformChannelRegistry();
        var active = new ChannelKey(platform, "a");
        registry.SetBinding(new(active, "a", AuthContextIds.Default, AuthContextIds.Default, 0));
        var lifecycle = new RecordingBroadcastLifecycle();
        using var coordinator = CreateCatalogCoordinator(catalog, registry, lifecycle);
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, switchCoordinator: coordinator)
            { SelectedPlatform = platform };
        editor.Load();
        var path = Path.Combine(Root, "switch-catalog.json");
        if (blockFirstWrite)
        {
            Directory.CreateDirectory(path + ".tmp");
        }
        else
        {
            catalog.Changed += (_, _) => Directory.CreateDirectory(path + ".tmp");
        }

        await editor.VisibleChannels.Single(channel => channel.ChannelId == "a").RemoveCommand.ExecuteAsync(null);

        var persisted = new ChannelCatalogStore(filePath: path);
        var expectedActive = blockFirstWrite ? "a" : hasReplacement ? "b" : null;
        Assert.Multiple(() =>
        {
            Assert.That(persisted.GetPlatformSettings(platform).ActiveChannelId, Is.EqualTo(expectedActive));
            Assert.That(persisted.FindEntry(active) is not null, Is.EqualTo(blockFirstWrite));
            Assert.That(registry.GetBinding(platform)?.Key.ChannelId, Is.EqualTo(expectedActive));
            Assert.That(lifecycle.Leaves, Is.EqualTo(blockFirstWrite ? 0 : 1));
            Assert.That(editor.VisibleChannels.Any(channel => channel.ChannelId == "a"), Is.EqualTo(blockFirstWrite));
        });
    }

    [Test]
    public async Task Refused_active_switch_preserves_saved_channel_and_removal_can_be_retried()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "refused.json"));
        catalog.Mutate(settings =>
        {
            settings.Channels =
            [
                new() { Platform = platform, ChannelId = "a", IsConfigured = true },
                new() { Platform = platform, ChannelId = "b", IsConfigured = true },
                new() { Platform = platform, ChannelId = "c", IsConfigured = true },
            ];
            settings.Platforms = [new() { Platform = platform, ActiveChannelId = "a" }];
        });
        var coordinator = new StubSwitchCoordinator(catalog);
        using var vm = new ChannelCatalogSettingsSectionViewModel(catalog, switchCoordinator: coordinator) { SelectedPlatform = platform };
        var contributor = new ChannelsSettingsSectionContributor(
            vm, new(catalog, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance)), catalog, coordinator);
        var session = new SettingsSessionState { Settings = new() };
        contributor.Load(session);
        using var dirty = contributor.SubscribeDirty(session, static () => { }, static () => { });

        var refuse = true;
        coordinator.Switch = target =>
        {
            Assert.That(catalog.GetActiveChannel(platform)?.ChannelId, Is.EqualTo("a"));
            Assert.That(catalog.FindEntry(new(platform, "a"))?.IsConfigured, Is.True);
            if (refuse)
            {
                return new(ChannelSwitchOutcome.BlockedByDebugSession, new ChannelKey(platform, "a"), "Отказ переключения");
            }

            return new(ChannelSwitchOutcome.Switched, target);
        };

        await vm.VisibleChannels.First().RemoveCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(vm.StatusNotice, Is.EqualTo("Отказ переключения"));
            Assert.That(catalog.GetPlatformSettings(platform).ActiveChannelId, Is.EqualTo("a"));
            Assert.That(vm.VisibleChannels.First().ChannelId, Is.EqualTo("a"));
        });

        refuse = false;
        await vm.VisibleChannels.First().RemoveCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(catalog.GetPlatformSettings(platform).ActiveChannelId, Is.EqualTo("b"));
            Assert.That(catalog.FindEntry(new(platform, "a")), Is.Null);
            Assert.That(coordinator.Switched, Has.Count.EqualTo(2));
        });

        catalog.Mutate(settings =>
        {
            settings.Channels.Add(new() { Platform = platform, ChannelId = "a", IsConfigured = true });
            settings.Platforms.Single().ActiveChannelId = "c";
        });
        vm.SelectedChannel!.DisplayName = "Правка после сохранения";
        Assert.Multiple(() =>
        {
            Assert.That(catalog.GetPlatformSettings(platform).ActiveChannelId, Is.EqualTo("c"));
            Assert.That(catalog.FindEntry(new(platform, "a"))?.IsConfigured, Is.True);
            Assert.That(vm.SelectedChannel.ChannelId, Is.EqualTo("b"));
            Assert.That(coordinator.Switched, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Saving_again_preserves_a_new_external_switch_policy_and_next_channel()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "repeat.json"));
        catalog.Mutate(settings =>
        {
            settings.Channels =
            [
                new() { Platform = platform, ChannelId = "a", IsConfigured = true },
                new() { Platform = platform, ChannelId = "b", IsConfigured = true },
            ];
            settings.Platforms = [new() { Platform = platform, ActiveChannelId = "a" }];
        });
        using var vm = new ChannelCatalogSettingsSectionViewModel(catalog, [new NullResolveAdapter(platform)]) { SelectedPlatform = platform };
        var contributor = new ChannelsSettingsSectionContributor(
            vm, new(catalog, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance)), catalog);
        var session = new SettingsSessionState { Settings = new() };
        contributor.Load(session);
        using var dirty = contributor.SubscribeDirty(session, static () => { }, static () => { });

        vm.SelectedSwitchModeOption = vm.SwitchModeOptions.Single(option => option.Mode == ChannelSwitchMode.PreselectedNext);
        vm.SelectedPreselectedNextOption = vm.PreselectedNextOptions.Single(option => option.ChannelId == "b");
        Assert.That((await contributor.SaveAsync(new(), appSettingsWritten: true)).Written, Is.True);

        catalog.Mutate(settings =>
        {
            settings.Platforms.Single().SwitchMode = ChannelSwitchMode.AutoDiscover;
            settings.Platforms.Single().PreselectedNextChannelId = null;
            settings.Channels.Single(channel => channel.ChannelId == "a").Handle = "external";
        });
        vm.SelectedChannel!.DisplayName = "Локальное имя";
        Assert.That((await contributor.SaveAsync(new(), appSettingsWritten: true)).Written, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(catalog.GetPlatformSettings(platform).SwitchMode, Is.EqualTo(ChannelSwitchMode.AutoDiscover));
            Assert.That(catalog.GetPlatformSettings(platform).PreselectedNextChannelId, Is.Null);
            Assert.That(catalog.FindEntry(new(platform, "a"))?.Handle, Is.EqualTo("external"));
            Assert.That(vm.SelectedChannel.ChannelId, Is.EqualTo("a"));
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Next_channel_selector_keeps_a_valid_selection_after_draft_removal()
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "next-selector.json"));
        catalog.Mutate(settings =>
        {
            settings.Channels =
            [
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "a", IsConfigured = true },
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "b", IsConfigured = true },
                new() { Platform = StreamingPlatform.Twitch, ChannelId = "c", IsConfigured = true },
            ];
            settings.Platforms = [new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = "a", PreselectedNextChannelId = "b" }];
        });
        using var vm = new ChannelCatalogSettingsSectionViewModel(catalog);
        vm.Load();
        var selector = new ComboBox { DataContext = vm };
        selector.SetBinding(ItemsControl.ItemsSourceProperty, nameof(vm.PreselectedNextOptions));
        selector.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(vm.SelectedPreselectedNextOption)) { Mode = BindingMode.TwoWay });
        Assert.That(selector.SelectedItem, Is.SameAs(vm.PreselectedNextOptions.Single(option => option.ChannelId == "b")));

        var next = vm.VisibleChannels.Single(channel => channel.ChannelId == "b");
        next.DisplayName = "Новое название";
        Assert.That(selector.SelectedItem, Is.EqualTo(new PreselectedNextChannelOption("b", "Новое название (b)")));

        next.RemoveCommand.Execute(null);
        Assert.That(selector.SelectedItem, Is.SameAs(vm.PreselectedNextOptions.Single(option => option.ChannelId is null)));
        Assert.That(vm.SelectedPreselectedNextOption.ChannelId, Is.Null);
    }

    [Test]
    public void Platform_without_account_or_monitoring_capabilities_keeps_saved_assignments_and_policy()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        Assert.That(catalog.Save(new()
        {
            Channels = [new() { Platform = platform, ChannelId = "vk-a", IsConfigured = true, BotAccountId = "vk-bot", BotVerifiedSubjectId = "vk-bot" }],
            Platforms = [new() { Platform = platform, ActiveChannelId = "vk-a", SwitchMode = ChannelSwitchMode.AutoDiscover }],
        }), Is.True);
        var adapter = new NullResolveAdapter(platform, SupportedCapabilities: PlatformCapabilities.None);
        using var catalogVm = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter]) { SelectedPlatform = platform };
        catalogVm.Load();
        var channel = catalogVm.VisibleChannels.Single();
        Assert.Multiple(() =>
        {
            Assert.That(channel.SupportsMonitoring, Is.False);
            Assert.That(catalogVm.SwitchModeOptions.Select(option => option.Mode), Is.EqualTo(new[] { ChannelSwitchMode.Manual }));
            Assert.That(channel.Roles.Select(role => role.CanManageAccount), Is.All.False);
            Assert.That(catalogVm.ValidateAssignments(), Is.Null);
        });
        channel.DisplayName = "Канал VK";
        var settings = catalog.Load();
        catalogVm.ApplyTo(settings);
        Assert.Multiple(() =>
        {
            Assert.That(settings.Platforms.Single().SwitchMode, Is.EqualTo(ChannelSwitchMode.AutoDiscover));
            Assert.That(settings.Channels.Single().GetAccountAssignment(PlatformAuthRole.Bot)?.IsVerified, Is.True);
        });
    }

    [Test]
    public async Task Removing_only_active_channel_clears_active_channel_via_switch_coordinator()
    {
        const StreamingPlatform platform = StreamingPlatform.YouTube;
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels-f7.json"));
        catalog.Mutate(settings =>
        {
            settings.Channels = [new() { Platform = platform, ChannelId = "UC_ONLY", DisplayName = "Only", IsConfigured = true }];
            settings.Platforms = [new() { Platform = platform, ActiveChannelId = "UC_ONLY", PreselectedNextChannelId = null }];
        });

        var coordinator = new StubSwitchCoordinator(catalog);
        using var vm = new ChannelCatalogSettingsSectionViewModel(catalog, switchCoordinator: coordinator) { SelectedPlatform = platform };
        vm.Load();

        await vm.VisibleChannels.Single().RemoveCommand.ExecuteAsync(null);

        Assert.Multiple(() =>
        {
            Assert.That(coordinator.ClearedPlatforms, Is.EqualTo(new[] { platform }));
            Assert.That(catalog.Load().Channels, Is.Empty);
            Assert.That(catalog.GetPlatformSettings(platform).ActiveChannelId, Is.Null);
        });
    }

    [Test]
    public async Task Active_removal_after_reload_removes_the_current_card()
    {
        const StreamingPlatform platform = StreamingPlatform.VkLive;
        var catalog = CreateSwitchCatalog(platform, hasReplacement: true);
        var probe = new TaskCompletionSource<ChannelLiveProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new NullResolveAdapter(platform, probe: _ => probe.Task);
        using var coordinator = CreateCatalogCoordinator(catalog, new(), new RecordingBroadcastLifecycle(), adapter);
        using var editor = new ChannelCatalogSettingsSectionViewModel(catalog, [adapter],
            switchCoordinator: coordinator, uiDispatcher: new ManualUiDispatcher()) { SelectedPlatform = platform };
        editor.Load();
        var oldCard = editor.SelectedChannel!;

        var removal = oldCard.RemoveCommand.ExecuteAsync(null);
        editor.Load();
        Assert.That(editor.SelectedChannel, Is.Not.SameAs(oldCard));
        Assert.That(editor.VisibleChannels.Select(channel => channel.ChannelId), Is.EqualTo(new[] { "a", "b" }));
        var replacement = editor.VisibleChannels.Single(channel => channel.ChannelId == "b");
        replacement.DisplayName = "Новое имя в черновике";
        probe.SetResult(new(false, true, null));
        await removal;

        Assert.Multiple(() =>
        {
            Assert.That(catalog.FindEntry(new(platform, "a")), Is.Null);
            Assert.That(editor.VisibleChannels, Is.EqualTo(new[] { replacement }));
            Assert.That(editor.SelectedChannel, Is.SameAs(replacement));
            Assert.That(replacement.IsActive, Is.True);
            Assert.That(replacement.DisplayName, Is.EqualTo("Новое имя в черновике"));
            Assert.That(editor.HasPendingEdits, Is.True);
        });
    }

    private ChannelCatalogStore CreateSwitchCatalog(StreamingPlatform platform, bool hasReplacement)
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "switch-catalog.json"));
        var ids = hasReplacement ? new[] { "a", "b" } : ["a"];
        catalog.Save(new()
        {
            Channels = ids.Select(id => new ChannelCatalogEntry
                { Platform = platform, ChannelId = id, DisplayName = id, IsConfigured = true }).ToList(),
            Platforms = [new() { Platform = platform, ActiveChannelId = "a" }],
        });
        return catalog;
    }

    private ChannelSwitchCoordinator CreateCatalogCoordinator(
        ChannelCatalogStore catalog, PlatformChannelRegistry registry, IBroadcastChannelLifecycle lifecycle,
        params IPlatformChannelAdapter[] adapters)
    {
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(Root, "switch-settings.json"));
        var target = new TargetChannelProvider(settings,
            new DebugChannelStore(filePath: Path.Combine(Root, "switch-debug.json")), DebugChannelOverride.None);
        return new(catalog, registry, new(catalog, [], NullLogger<ChannelCatalogReconciler>.Instance),
            new PlatformAuthRegistry([]), lifecycle, adapters, [], target,
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance), TimeProvider.System,
            NullLogger<ChannelSwitchCoordinator>.Instance);
    }

    private sealed class RecordingBroadcastLifecycle : IBroadcastChannelLifecycle
    {
        public int Leaves { get; private set; }

        public Task LeaveActiveChannelAsync(StreamingPlatform platform, ChannelKey? expectedChannel,
            CancellationToken cancellationToken = default)
        {
            Leaves++;
            return Task.CompletedTask;
        }

        public Task ReplaceActiveChannelAsync(StreamingPlatform platform, ChannelKey? fromChannel, ChannelCatalogEntry toChannel,
            StreamInfo? confirmedStream, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

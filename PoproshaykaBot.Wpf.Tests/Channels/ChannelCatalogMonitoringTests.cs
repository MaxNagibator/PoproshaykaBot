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
public sealed class ChannelCatalogMonitoringTests : ChannelCatalogProfileTests
{
    [Test]
    public async Task StreamInfoTile_and_StreamMonitoringViewModel_surface_active_channel_preselected_next_and_monitoring_issues()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(null, Path.Combine(Root, "channels.json"));
        var ytA = new ChannelKey(StreamingPlatform.YouTube, "UC_A");
        var ytB = new ChannelKey(StreamingPlatform.YouTube, "UC_B");
        catalog.Mutate(s =>
        {
            s.Channels =
            [
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_A", DisplayName = "Канал A", IsConfigured = true, MonitoringEnabled = true },
                new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_B", DisplayName = "Канал B", IsConfigured = true, MonitoringEnabled = true },
            ];
            s.Platforms =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ActiveChannelId = "UC_A",
                    SwitchMode = ChannelSwitchMode.PreselectedNext,
                    PreselectedNextChannelId = "UC_B",
                },
            ];
        });

        var platform = new StubPlatform(StreamingPlatform.YouTube, "YouTube", "Канал A");
        var registry = new StubPlatformRegistry(platform);

        using var tile = new StreamInfoTileViewModel(
            registry,
            bus,
            NullLogger<StreamInfoTileViewModel>.Instance,
            new ManualUiDispatcher(),
            new NoOpLauncher(),
            catalogStore: catalog);

        Assert.Multiple(() =>
        {
            Assert.That(tile.HasActiveChannel, Is.True);
            Assert.That(tile.ActiveChannelDisplayName, Is.EqualTo("Канал A"));
            Assert.That(tile.HasPreselectedNext, Is.True);
            Assert.That(tile.PreselectedNextText, Does.Contain("Канал B"));
            Assert.That(tile.HasMonitoringIssue, Is.False);
        });

        var unavailableSnap = new ChannelMonitoringSnapshot(
            ytB,
            "Канал B",
            ChannelMonitoringAvailability.Unavailable,
            MonitoringUnavailableReason.AccessUnverified,
            "Доступ канала B не подтверждён",
            StreamStatus.Unknown,
            null,
            DateTimeOffset.UtcNow,
            false);

        using var monitoring = new StreamMonitoringViewModel(bus, registry);
        await bus.PublishAsync(new ChannelMonitoringStateChanged(StreamingPlatform.YouTube, ytB, unavailableSnap));

        var ytGroup = monitoring.Groups.First(g => g.Platform == StreamingPlatform.YouTube);
        Assert.Multiple(() =>
        {
            Assert.That(tile.HasMonitoringIssue, Is.True);
            Assert.That(tile.MonitoringIssueText, Does.Contain("Канал B"));
            Assert.That(ytGroup.Channels.IsReported, Is.True);
            Assert.That(ytGroup.Channels.Severity, Is.EqualTo(StatusSeverity.Error));
            Assert.That(ytGroup.Channels.Tooltip, Does.Contain("Доступ канала B"));
        });

        catalog.Mutate(settings =>
        {
            var routing = settings.Platforms.Single();
            routing.ActiveChannelId = "UC_B";
            routing.PreselectedNextChannelId = "UC_A";
        });

        Assert.Multiple(() =>
        {
            Assert.That(tile.ActiveChannelDisplayName, Is.EqualTo("Канал B"));
            Assert.That(tile.PreselectedNextText, Does.Contain("Канал A"));
        });
    }

    [Test]
    public void StreamInfoTile_uses_the_twitch_debug_target_instead_of_the_catalog()
    {
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(Root, "channels.json"));
        catalog.Mutate(settings => settings.Channels.Add(new()
        {
            Platform = StreamingPlatform.Twitch,
            ChannelId = "123",
            DisplayName = "Канал из каталога",
            IsConfigured = true,
        }));

        using var tile = new StreamInfoTileViewModel(
            new StubPlatformRegistry(new StubPlatform(StreamingPlatform.Twitch, "Twitch", "debug-channel")
            {
                UsesChannelCatalog = false,
            }),
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            NullLogger<StreamInfoTileViewModel>.Instance,
            new ManualUiDispatcher(),
            new NoOpLauncher(),
            catalogStore: catalog);

        Assert.That(tile.ActiveChannelDisplayName, Is.EqualTo("debug-channel"));
    }
}

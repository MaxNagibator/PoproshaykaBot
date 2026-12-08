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
public sealed class ChannelSwitchPromptBannerTests : ChannelCatalogProfileTests
{
    [Test]
    public async Task ChannelSwitchPromptBanner_handles_one_and_two_starts_dismiss_and_suppress()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var coordinator = new StubSwitchCoordinator();
        using var banner = new ChannelSwitchPromptBannerViewModel(
            coordinator,
            bus,
            NullLogger<ChannelSwitchPromptBannerViewModel>.Instance);

        var statuses = new List<(string Message, StatusSeverity Severity)>();
        banner.StatusReported += (msg, sev) => statuses.Add((msg, sev));

        Assert.That(banner.IsVisible, Is.False);

        var ytB = new ChannelKey(StreamingPlatform.YouTube, "UC_B");
        var ytC = new ChannelKey(StreamingPlatform.YouTube, "UC_C");
        var single = new AutoDiscoverPrompt(
            StreamingPlatform.YouTube,
            new(StreamingPlatform.YouTube, "UC_A"),
            "Канал A",
            [new(ytB, "Канал B", "sb", "Эфир B", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        await bus.PublishAsync(new AutoDiscoverPromptChanged(StreamingPlatform.YouTube, single));

        Assert.Multiple(() =>
        {
            Assert.That(banner.IsVisible, Is.True);
            Assert.That(banner.HasMultipleCandidates, Is.False);
            Assert.That(banner.SelectedCandidate?.Channel, Is.EqualTo(ytB));
        });

        await banner.ConfirmCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(coordinator.Confirmed, Is.EqualTo(new[] { (StreamingPlatform.YouTube, ytB) }));
            Assert.That(statuses[^1].Severity, Is.EqualTo(StatusSeverity.Info));
        });

        var two = new AutoDiscoverPrompt(
            StreamingPlatform.YouTube,
            ytB,
            "Канал B",
            [
                new(new(StreamingPlatform.YouTube, "UC_A"), "Канал A", "sa", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                new(ytC, "Канал C", "sc", "Эфир C", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            ]);
        await bus.PublishAsync(new AutoDiscoverPromptChanged(StreamingPlatform.YouTube, two));

        Assert.Multiple(() =>
        {
            Assert.That(banner.IsVisible, Is.True);
            Assert.That(banner.HasMultipleCandidates, Is.True);
            Assert.That(banner.Candidates, Has.Count.EqualTo(2));
        });

        banner.SelectedCandidate = banner.Candidates[1];
        await banner.ConfirmCommand.ExecuteAsync(null);
        Assert.That(coordinator.Confirmed[^1], Is.EqualTo((StreamingPlatform.YouTube, ytC)));

        await banner.DismissCommand.ExecuteAsync(null);
        Assert.That(coordinator.DismissedPlatforms, Contains.Item(StreamingPlatform.YouTube));

        await bus.PublishAsync(new AutoDiscoverPromptChanged(StreamingPlatform.YouTube, single));
        Assert.That(banner.IsVisible, Is.True);
        banner.Suppress();
        Assert.That(banner.IsVisible, Is.False);
    }
}

using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using Microsoft.AspNetCore.Http;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Chat.Handlers;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Text;

namespace PoproshaykaBot.Core.Tests.Chat.AutomaticMessages;

[TestFixture]
public sealed class AutomaticMessageLifecycleTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task ConnectionGreeting_OnlyRetriesWithinItsOriginalStream(bool ended, bool newStream)
    {
        using var directory = new TestProfile();
        var channel = new ChannelKey(StreamingPlatform.YouTube, "education");
        var events = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(filePath: directory.PathFor("channels.json"));
        catalog.Mutate(data => data.Channels.Add(new()
        {
            Platform = channel.Platform,
            ChannelId = channel.ChannelId,
            IsConfigured = true,
        }));
        var app = new SettingsManager(NullLogger<SettingsManager>.Instance, directory.PathFor("settings.json"));
        var rules = new AutomaticMessageStore(app, new PollsStore(filePath: directory.PathFor("polls.json")),
            filePath: directory.PathFor("automatic-messages.json"));
        var youtube = Substitute.For<IYouTubeActiveBroadcastSource>();
        var original = new YouTubeBroadcastSummary("video-a", channel.ChannelId, "Образование", "chat-a", "Live", DateTimeOffset.UnixEpoch);
        youtube.GetActiveBroadcast(channel).Returns(original);
        var platform = Substitute.For<IChatPlatform>();
        platform.Id.Returns(channel.Platform);
        platform.IsEnabled.Returns(true);
        platform.IsConnected.Returns(true);
        var messenger = Substitute.For<IPlatformMessenger>();
        platform.Messenger.Returns(messenger);
        var sent = new TrackedChatSend(ChatEnqueueResult.Queued, Task.FromResult(
            new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent)));
        messenger.SendTrackedTo(Arg.Any<ChatOrigin>(), Arg.Any<string>(), ChatSendCategory.Greeting, Arg.Any<CommandResponseMark>())
            .Returns(new TrackedChatSend(ChatEnqueueResult.NotConnected), sent);
        await using var overlay = new SseService(app, new ObsChatStore(events, filePath: directory.PathFor("overlay.json")),
            NullLogger<SseService>.Instance, new SseChannelOptions(), new SseClientRegistry(), new SseDropMetrics());
        var dispatcher = new AutomaticMessageDispatcher(rules, new ChatPlatformRegistry([platform]), new PlatformChannelRegistry(),
            catalog, new DefaultBroadcastPlatformTargetsProvider(), new BroadcastProfilesStore(filePath: directory.PathFor("profiles.json")),
            events, overlay, TimeProvider.System, NullLogger<AutomaticMessageDispatcher>.Instance, youtube);
        using var lifecycle = new AutomaticMessageLifecycle(dispatcher, events);

        await events.PublishAsync(new BotJoinedChannel(channel.Platform, "Образование"));
        if (ended)
        {
            await events.PublishAsync(new StreamWentOffline(channel.Platform, "Образование", ChannelId: channel.ChannelId));
        }

        youtube.GetActiveBroadcast(channel).Returns(newStream ? original with { VideoId = "video-b", LiveChatId = "chat-b" } : original);
        await dispatcher.RetryWaitingAsync(channel.Platform);
        await dispatcher.RetryWaitingAsync(channel.Platform);

        messenger.Received(ended || newStream ? 1 : 2).SendTrackedTo(
            Arg.Is<ChatOrigin>(origin => origin.Channel == channel && origin.ChatId == "chat-a"),
            app.Current.ChatMessages.Connection, ChatSendCategory.Greeting, Arg.Any<CommandResponseMark>());
        messenger.DidNotReceive().SendTrackedTo(Arg.Is<ChatOrigin>(origin => origin.ChatId == "chat-b"),
            Arg.Any<string>(), Arg.Any<ChatSendCategory>(), Arg.Any<CommandResponseMark>());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DeliveryDeduplicatesChatRoutesAndUsesOneSeparateOverlayPublication(bool sendToChat)
    {
        using var directory = new TestProfile();
        var channel = new ChannelKey(StreamingPlatform.Twitch, "twitch");
        var youtubeChannel = new ChannelKey(StreamingPlatform.YouTube, "education");
        var events = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var app = new SettingsManager(NullLogger<SettingsManager>.Instance, directory.PathFor("settings.json"));
        var rules = new AutomaticMessageStore(app, new PollsStore(filePath: directory.PathFor("polls.json")),
            filePath: directory.PathFor("automatic-messages.json"));
        var image = new string('a', 64);
        var rule = new AutomaticMessageRule
        {
            Trigger = AutomaticMessageTrigger.FirstViewerMessage,
            Name = "Объявление",
            Text = sendToChat ? "Ссылка" : string.Empty,
            ImageId = image,
            Destinations = sendToChat
                ? [new(AutomaticMessageDestinationKind.SourceChat), new(AutomaticMessageDestinationKind.Channel, channel),
                    new(AutomaticMessageDestinationKind.ProfileChats), new(AutomaticMessageDestinationKind.Overlay)]
                : [new(AutomaticMessageDestinationKind.Overlay)],
        };
        rules.Mutate(data =>
        {
            data.Rules.Clear();
            data.Rules.Add(rule);
        });
        var platform = Substitute.For<IChatPlatform>();
        platform.Id.Returns(channel.Platform);
        platform.IsEnabled.Returns(true);
        platform.IsConnected.Returns(true);
        var messenger = Substitute.For<IPlatformMessenger>();
        platform.Messenger.Returns(messenger);
        messenger.SendTrackedTo(Arg.Any<ChatOrigin>(), "Ссылка", ChatSendCategory.Greeting, Arg.Any<CommandResponseMark>())
            .Returns(new TrackedChatSend(ChatEnqueueResult.Queued, Task.FromResult(
                new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent))));
        var youtubePlatform = Substitute.For<IChatPlatform>();
        youtubePlatform.Id.Returns(youtubeChannel.Platform);
        youtubePlatform.IsEnabled.Returns(true);
        youtubePlatform.IsConnected.Returns(true);
        var youtubeMessenger = Substitute.For<IPlatformMessenger>();
        youtubePlatform.Messenger.Returns(youtubeMessenger);
        youtubeMessenger.SendTrackedTo(Arg.Any<ChatOrigin>(), "Ссылка", ChatSendCategory.Greeting, Arg.Any<CommandResponseMark>())
            .Returns(new TrackedChatSend(ChatEnqueueResult.Queued, Task.FromResult(
                new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent))));
        var youtube = Substitute.For<IYouTubeActiveBroadcastSource>();
        youtube.GetActiveBroadcast(youtubeChannel).Returns(
            new YouTubeBroadcastSummary("video-a", youtubeChannel.ChannelId, "Образование", "chat-a", "Live", DateTimeOffset.UnixEpoch));
        await using var overlay = new SseService(app, new ObsChatStore(events, filePath: directory.PathFor("overlay.json")),
            NullLogger<SseService>.Instance, new SseChannelOptions(), new SseClientRegistry(), new SseDropMetrics());
        var bindings = new PlatformChannelRegistry();
        bindings.SetBinding(new(channel, channel.ChannelId, "default", "default", 1));
        bindings.SetBinding(new(youtubeChannel, youtubeChannel.ChannelId, "default", "default", 1));
        var targets = Substitute.For<IBroadcastPlatformTargetsProvider>();
        targets.GetTargetPlatforms(Arg.Any<Guid?>()).Returns(new HashSet<StreamingPlatform> { channel.Platform, youtubeChannel.Platform });
        var dispatcher = new AutomaticMessageDispatcher(rules, new ChatPlatformRegistry([platform, youtubePlatform]), bindings,
            new(filePath: directory.PathFor("channels.json")), targets,
            new(filePath: directory.PathFor("profiles.json")), events, overlay, TimeProvider.System,
            NullLogger<AutomaticMessageDispatcher>.Instance, youtube);
        var reportedOverlays = 0;
        using var subscription = events.Subscribe<AutomaticMessageDelivered>(delivery =>
        {
            if (delivery.Channel is null && delivery.Outcome == AutomaticMessageOutcome.Accepted)
                Interlocked.Increment(ref reportedOverlays);
        });
        overlay.Start();
        var context = new DefaultHttpContext();
        using var response = new MemoryStream();
        context.Response.Body = response;
        Assert.That(overlay.AddClient(context.Response), Is.True);

        await dispatcher.DispatchAsync(new(rule.Trigger, DateTimeOffset.UtcNow, SourceChannel: channel), CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (response.Length == 0) await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);

        Assert.Multiple(() =>
        {
            Assert.That(reportedOverlays, Is.EqualTo(1));
            Assert.That(Encoding.UTF8.GetString(response.ToArray()), Does.Contain(image));
        });
        messenger.Received(sendToChat ? 1 : 0).SendTrackedTo(Arg.Is<ChatOrigin>(origin => origin.Channel == channel), "Ссылка",
            ChatSendCategory.Greeting, Arg.Is<CommandResponseMark>(mark => mark.Target == CommandResponseTarget.Chat && mark.Image == null));
        youtubeMessenger.Received(sendToChat ? 1 : 0).SendTrackedTo(
            Arg.Is<ChatOrigin>(origin => origin.Channel == youtubeChannel && origin.ChatId == "chat-a"), "Ссылка",
            ChatSendCategory.Greeting, Arg.Is<CommandResponseMark>(mark => mark.Target == CommandResponseTarget.Chat && mark.Image == null));
        await overlay.StopAsync();
    }

    [Test]
    public async Task TimerDiagnosticsKeepEachConfiguredIntervalAndDeliveryAfterStopping()
    {
        using var directory = new TestProfile();
        var channel = new ChannelKey(StreamingPlatform.Twitch, "twitch");
        var events = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var catalog = new ChannelCatalogStore(filePath: directory.PathFor("channels.json"));
        var app = new SettingsManager(NullLogger<SettingsManager>.Instance, directory.PathFor("settings.json"));
        var rules = new AutomaticMessageStore(app, new PollsStore(filePath: directory.PathFor("polls.json")),
            filePath: directory.PathFor("automatic-messages.json"));
        AutomaticMessageRule Timer(string name, int seconds) => new()
        {
            Trigger = AutomaticMessageTrigger.Timer, Name = name, Text = name + " {counter}",
            IntervalSeconds = seconds, Destinations = [new(AutomaticMessageDestinationKind.Channel, channel)],
        };
        var first = Timer("Первая", 180);
        var second = Timer("Вторая", 420);
        rules.Mutate(data =>
        {
            data.Rules.Clear();
            data.Rules.AddRange([first, second]);
        });
        var platform = Substitute.For<IChatPlatform>();
        platform.Id.Returns(channel.Platform);
        platform.IsEnabled.Returns(true);
        platform.IsConnected.Returns(true);
        var messenger = Substitute.For<IPlatformMessenger>();
        platform.Messenger.Returns(messenger);
        messenger.SendTrackedTo(Arg.Any<ChatOrigin>(), "Вторая 1", ChatSendCategory.ScheduledBroadcast, Arg.Any<CommandResponseMark>())
            .Returns(new TrackedChatSend(ChatEnqueueResult.Queued, Task.FromResult(
                new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent))));
        await using var overlay = new SseService(app, new ObsChatStore(events, filePath: directory.PathFor("overlay.json")),
            NullLogger<SseService>.Instance, new SseChannelOptions(), new SseClientRegistry(), new SseDropMetrics());
        var registry = new ChatPlatformRegistry([platform]);
        var profiles = new BroadcastProfilesStore(filePath: directory.PathFor("profiles.json"));
        var targets = new DefaultBroadcastPlatformTargetsProvider();
        var dispatcher = new AutomaticMessageDispatcher(rules, registry, new PlatformChannelRegistry(), catalog, targets, profiles,
            events, overlay, TimeProvider.System, NullLogger<AutomaticMessageDispatcher>.Instance);
        await using var scheduler = new BroadcastScheduler(new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance),
            targets, app, events, TimeProvider.System, NullLogger<BroadcastScheduler>.Instance, profiles, rules, dispatcher, registry);
        scheduler.Start("twitch");
        var firstNext = scheduler.GetNextBroadcastTime(first.Id);
        rules.Mutate(data => data.Rules[1] = second with { IntervalSeconds = 600 });
        scheduler.RefreshSchedule();
        Assert.That(scheduler.GetNextBroadcastTime(first.Id), Is.EqualTo(firstNext));
        await scheduler.ManualSendAsync(second.Id);
        scheduler.Stop();

        var diagnostics = scheduler.CaptureTimerJobs();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Select(row => (row.RuleId, row.Interval, row.IsActive)), Is.EqualTo(new[]
            {
                ((Guid?)first.Id, (TimeSpan?)TimeSpan.FromMinutes(3), (bool?)false),
                ((Guid?)second.Id, (TimeSpan?)TimeSpan.FromMinutes(10), (bool?)false),
            }));
            Assert.That(diagnostics[0].Delivery, Is.Null);
            Assert.That(diagnostics[1].Delivery, Does.Contain("Площадка приняла сообщение"));
            Assert.That(diagnostics.Select(row => row.NextRunAt), Is.All.Null);
        });
        messenger.Received(1).SendTrackedTo(Arg.Is<ChatOrigin>(origin => origin.Channel == channel), "Вторая 1",
            ChatSendCategory.ScheduledBroadcast, Arg.Any<CommandResponseMark>());
    }

    private sealed class TestProfile : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("automatic-message-lifecycle");

        public string PathFor(string name) => Path.Combine(_root.FullName, name);

        public void Dispose() => _root.Delete(recursive: true);
    }
}

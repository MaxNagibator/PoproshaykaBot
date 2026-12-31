using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Chat.Handlers;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Di;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Moderation;
using PoproshaykaBot.Core.Infrastructure.Events.Polling;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Infrastructure.Logging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Polls.Handlers;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Tests.Debugging;
using PoproshaykaBot.Core.Tests.Twitch.EventSub;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.Tests.Chat.AutomaticMessages;

[TestFixture]
[NonParallelizable]
public sealed class LegacyPublicationParityTests
{
    private static readonly ChannelKey Twitch = new(StreamingPlatform.Twitch, "twitch-test");
    private static readonly ChannelKey YouTube = new(StreamingPlatform.YouTube, "youtube-test");
    private static readonly Guid Profile = new("4769fdb9-c6c3-478e-a64d-5ca4046c4637");
    private static readonly Guid FirstTimer = new("83b07b0e-f329-4940-92e9-c9cfe6b51546");
    private static readonly Guid SecondTimer = new("33db07ba-38b9-4018-aa93-e188ab94bd53");
    private static readonly string Image = new('a', 64);
    private static readonly string[] LegacyPublications = """
        connect | Twitch/twitch-test/twitch-test | connection
        connect | YouTube/youtube-test/youtube-test-chat | connection
        welcome | Twitch/twitch-test/twitch-test | welcome Viewer
        welcome | YouTube/youtube-test/youtube-test-chat | welcome Viewer
        bye-command | Twitch/twitch-test/twitch-test | farewell Viewer
        return | Twitch/twitch-test/twitch-test | welcome Viewer
        points | Twitch/twitch-test/twitch-test | -2 балла Viewer
        points | YouTube/youtube-test/youtube-test-chat | +5 баллов Viewer
        polls | Twitch/twitch-test/twitch-test | poll-start Question
        polls | Twitch/twitch-test/twitch-test | poll-progress Question 6
        polls | Twitch/twitch-test/twitch-test | poll-end A
        polls | Twitch/twitch-test/twitch-test | poll-terminated Question
        polls | Twitch/twitch-test/twitch-test | poll-archived Question
        stream-online | Twitch/twitch-test/twitch-test | stream-start
        stream-online | YouTube/youtube-test/youtube-test-chat | stream-start
        first-timer | YouTube/youtube-test/youtube-test-chat | first 1
        second-timer | YouTube/youtube-test/youtube-test-chat | second 1
        stream-offline | Twitch/twitch-test/twitch-test | stream-stop
        stream-offline | YouTube/youtube-test/youtube-test-chat | stream-stop
        stream-offline | Twitch/twitch-test/twitch-test | stream-stats 3м 0с 0 0
        stream-offline | YouTube/youtube-test/youtube-test-chat | stream-stats 3м 0с 0 0
        disconnect | Twitch/twitch-test/twitch-test | farewell Viewer disconnection
        disconnect | YouTube/youtube-test/youtube-test-chat | farewell Viewer disconnection
        overlay | first 1 | aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
        """.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    [Test]
    public async Task LegacySettingsProduceEquivalentPublications()
    {
        var root = Directory.CreateTempSubdirectory("legacy-publication-parity");
        var previousProfile = Environment.GetEnvironmentVariable(AppPaths.BaseDirectoryEnvironmentVariable);
        Environment.SetEnvironmentVariable(AppPaths.BaseDirectoryEnvironmentVariable, root.FullName);
        AppPaths.Refresh();
        try
        {
            await RunScenarioAsync(root.FullName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.BaseDirectoryEnvironmentVariable, previousProfile);
            AppPaths.Refresh();
            root.Delete(recursive: true);
        }
    }

    private static async Task RunScenarioAsync(string root)
    {
        string PathFor(string name) => Path.Combine(root, name);
        var clock = new ManualTimeProvider();
        var legacy = new SettingsManager(NullLogger<SettingsManager>.Instance, PathFor("settings.json"));
        legacy.Mutate(settings =>
        {
            settings.Twitch.Channel = Twitch.ChannelId;
            var chat = settings.ChatMessages;
            chat.ConnectionEnabled = chat.DisconnectionEnabled = chat.WelcomeEnabled = chat.FarewellEnabled = true;
            chat.PunishmentEnabled = chat.RewardEnabled = true;
            chat.Connection = "connection";
            chat.Disconnection = "disconnection";
            chat.Welcome = "welcome {username}";
            chat.Farewell = "farewell {username}";
            chat.PunishmentMessage = "-{points} {username}";
            chat.RewardMessage = "+{points} {username}";
            var broadcasts = settings.Twitch.AutoBroadcast;
            broadcasts.AutoBroadcastEnabled = broadcasts.StreamStatusNotificationsEnabled = true;
            broadcasts.StreamStartMessage = "stream-start";
            broadcasts.StreamStopMessage = "stream-stop";
            broadcasts.StreamEndStatsMessage = "stream-stats {duration} {messages} {chatters}";
            broadcasts.Broadcasts =
            [
                new() { Id = FirstTimer, Name = "First", IntervalMinutes = 2,
                    MessageTemplate = "first {counter}", ShowInOverlay = true, OverlayImageId = Image,
                    BroadcastProfileIds = [Profile] },
                new() { Id = SecondTimer, Name = "Second", IntervalMinutes = 3, MessageTemplate = "second {counter}" },
            ];
        });
        var polls = new PollsStore(filePath: PathFor("polls.json"));
        polls.Mutate(settings =>
        {
            var templates = settings.ChatTemplates;
            templates.StartEnabled = templates.ProgressEnabled = templates.EndEnabled = true;
            templates.TerminatedEnabled = templates.ArchivedEnabled = true;
            templates.StartTemplate = "poll-start {title}";
            templates.ProgressTemplate = "poll-progress {title} {totalVotes}";
            templates.EndTemplate = "poll-end {winner}";
            templates.TerminatedTemplate = "poll-terminated {title}";
            templates.ArchivedTemplate = "poll-archived {title}";
        });
        var profiles = new BroadcastProfilesStore(filePath: PathFor("profiles.json"));
        profiles.Mutate(settings =>
        {
            settings.Profiles.Add(new() { Id = Profile, Name = "Test" });
            settings.LastAppliedProfileId = Profile;
        });
        var profilePlatforms = new BroadcastProfilePlatformsStore(filePath: PathFor("profile-platforms.json"));
        profilePlatforms.SetPlatforms(Profile, [StreamingPlatform.YouTube]);
        var bindings = new PlatformChannelRegistry();
        var catalog = new ChannelCatalogStore(filePath: PathFor("channels.json"));
        var publications = new List<Publication>();
        var platforms = new[] { Twitch, YouTube }.Select(channel =>
        {
            bindings.SetBinding(new(channel, channel.ChannelId, "default", "default", 1));
            catalog.Mutate(data => data.Channels.Add(new()
            {
                Platform = channel.Platform, ChannelId = channel.ChannelId, IsConfigured = true,
            }));
            return RecordingPlatform(channel, publications);
        }).ToArray();
        var youtube = Substitute.For<IYouTubeActiveBroadcastSource>();
        var youtubeBroadcast = new YouTubeBroadcastSummary(
            "video-test", YouTube.ChannelId, YouTube.ChannelId, ChatId(YouTube), "Live", clock.GetUtcNow());
        youtube.GetActiveBroadcast(YouTube).Returns(youtubeBroadcast);
        youtube.CurrentBroadcast.Returns(youtubeBroadcast);
        platforms[1].StreamStatus.CurrentStatus.Returns(StreamStatus.Online);
        platforms[1].StreamStatus.CurrentStream.Returns(new StreamInfo
        {
            Id = youtubeBroadcast.VideoId, StartedAt = clock.GetUtcNow().UtcDateTime,
        });
        var services = new ServiceCollection();
        services.AddCoreInfrastructure(new UiLogSink(), registerLogging: false)
            .AddStatistics().AddSettingsStores().AddDebugChannel(DebugChannelOverride.None)
            .AddTwitchClients().AddChatPipeline().AddStreamMonitoring().AddBroadcasting().AddPolls().AddHttpServer();
        services.AddLogging(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(new SettingsManager(NullLogger<SettingsManager>.Instance, PathFor("settings.json")));
        services.AddSingleton(polls);
        services.AddSingleton(profiles);
        services.AddSingleton(profilePlatforms);
        services.AddSingleton(bindings);
        services.AddSingleton(catalog);
        services.AddSingleton<IChatPlatformRegistry>(new ChatPlatformRegistry(platforms));
        services.AddSingleton<IYouTubeActiveBroadcastSource>(youtube);
        services.AddSingleton<ITargetChannelProvider>(new FakeTargetChannelProvider(Twitch.ChannelId));
        services.AddSingleton(new BroadcastHistoryStore(NullLogger<BroadcastHistoryStore>.Instance, PathFor("history.json"), PathFor("sessions.json")));
        services.AddSingleton(provider => new ActiveBroadcastStore(provider.GetRequiredService<BroadcastHistoryStore>(),
            NullLogger<ActiveBroadcastStore>.Instance, PathFor("active.json"), PathFor("legacy-active.json")));
        services.AddSingleton(provider => new ObsChatStore(provider.GetRequiredService<IEventBus>(), filePath: PathFor("overlay.json")));
        services.AddSingleton(new CommandSettingsStore(filePath: PathFor("commands.json")));
        var core = typeof(ChatPipelineHandler).Assembly;
        var rulesStore = core.GetType("PoproshaykaBot.Core.Settings.Stores.AutomaticMessageStore");
        if (rulesStore is not null)
        {
            services.AddSingleton(rulesStore, provider => ActivatorUtilities.CreateInstance(provider, rulesStore, PathFor("automatic-messages.json")));
        }

        await using var container = services.BuildServiceProvider();
        var bus = container.GetRequiredService<IEventBus>();
        var tracker = container.GetRequiredService<CommandResponseTracker>();
        _ = container.GetRequiredService<ChatPipelineHandler>();
        _ = container.GetRequiredService<FarewellMessageHandler>();
        _ = container.GetRequiredService<ModerationChatNotificationHandler>();
        _ = container.GetRequiredService<PollChatAnnouncementHandler>();
        _ = container.GetRequiredService<StreamStatusBroadcastHandler>();
        _ = container.GetRequiredService<StreamSessionStatisticsHandler>();
        _ = container.GetRequiredService<SseChatBridgeHandler>();
        var greeting = core.GetType("PoproshaykaBot.Core.Chat.Handlers.AutomaticMessageLifecycle")
            ?? core.GetType("PoproshaykaBot.Core.Chat.Handlers.ConnectionGreetingHandler", throwOnError: true)!;
        _ = container.GetRequiredService(greeting);
        var overlay = container.GetRequiredService<SseService>();
        overlay.Start();
        using var rendered = new OverlayCapture();
        var response = new DefaultHttpContext().Response;
        response.Body = rendered;
        Assert.That(overlay.AddClient(response), Is.True);

        var offset = 0;
        var transcript = new List<string>();
        async Task RecordAsync(string step)
        {
            var sends = publications.Skip(offset).ToArray();
            offset += sends.Length;
            transcript.AddRange(sends.Select(send => $"{step} | {send.Channel.Platform}/{send.Channel.ChannelId}/{send.Chat} | {send.Text}"));
            foreach (var send in sends)
            {
                if (send.Mark is not { Image: not null } mark) continue;
                var echoId = $"echo-{step}-{send.Channel.Platform}";
                tracker.Expect(send.Channel.Platform, echoId, mark, send.Channel, send.Chat);
                await bus.PublishAsync(new RawChatMessageReceived(
                    Message(send.Channel, echoId, send.Text, isBot: true), clock.GetUtcNow()));
            }
        }

        await bus.PublishAsync(new PlatformConnectionChanged(Twitch.Platform, BotLifecyclePhase.Connected));
        await bus.PublishAsync(new PlatformConnectionChanged(YouTube.Platform, BotLifecyclePhase.Connected));
        await bus.PublishAsync(new BotJoinedChannel(Twitch.Platform, Twitch.ChannelId));
        await bus.PublishAsync(new BotJoinedChannel(YouTube.Platform, YouTube.ChannelId));
        await RecordAsync("connect");
        await bus.PublishAsync(new RawChatMessageReceived(Message(Twitch, "viewer-twitch", "first"), clock.GetUtcNow()));
        await bus.PublishAsync(new RawChatMessageReceived(Message(YouTube, "viewer-youtube", "first"), clock.GetUtcNow()));
        await RecordAsync("welcome");
        await bus.PublishAsync(new RawChatMessageReceived(Message(Twitch, "bye-twitch", "!пока"), clock.GetUtcNow()));
        await RecordAsync("bye-command");
        await bus.PublishAsync(new RawChatMessageReceived(Message(Twitch, "return-twitch", "return"), clock.GetUtcNow()));
        await RecordAsync("return");
        await bus.PublishAsync(new UserPunished(new(Twitch.Platform, "viewer"), "Viewer", 2, Twitch.ChannelId, Twitch));
        await bus.PublishAsync(new UserRewarded(new(YouTube.Platform, "viewer"), "Viewer", 5, YouTube.ChannelId, YouTube));
        await RecordAsync("points");

        var poll = new PollSnapshot("poll", null, "Question", [new("a", "A", 4, 0, 0), new("b", "B", 2, 0, 0)],
            clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().AddMinutes(1).UtcDateTime, false, 0, PollSnapshotStatus.Active, null);
        await bus.PublishAsync(new PollStarted(poll));
        await bus.PublishAsync(new PollProgressed(poll));
        await bus.PublishAsync(new PollProgressed(poll));
        await bus.PublishAsync(new PollFinalized(poll, poll.Choices[0], false));
        await bus.PublishAsync(new PollTerminated(poll));
        await bus.PublishAsync(new PollArchived(poll));
        await RecordAsync("polls");

        await bus.PublishAsync(new StreamWentOnline(Twitch.Platform, Twitch.ChannelId,
            new() { Id = "stream-test", StartedAt = clock.GetUtcNow().UtcDateTime }, ChannelId: Twitch.ChannelId));
        await RecordAsync("stream-online");
        clock.Advance(TimeSpan.FromMinutes(2));
        await RecordAsync("first-timer");
        clock.Advance(TimeSpan.FromMinutes(1));
        await RecordAsync("second-timer");
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var endedSubscription = bus.Subscribe<BroadcastEnded>(_ => ended.TrySetResult());
        await bus.PublishAsync(new StreamWentOffline(Twitch.Platform, Twitch.ChannelId, ChannelId: Twitch.ChannelId));
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await RecordAsync("stream-offline");
        await bus.PublishAsync(new PlatformConnectionChanged(Twitch.Platform, BotLifecyclePhase.Disconnecting));
        await bus.PublishAsync(new PlatformConnectionChanged(YouTube.Platform, BotLifecyclePhase.Disconnecting));
        await RecordAsync("disconnect");

        overlay.AddChatMessage(new ChatMessageData { Platform = Twitch.Platform, Message = OverlayCapture.End });
        await rendered.Complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await overlay.StopAsync();
        transcript.AddRange(rendered.Media);

        var capture = Environment.GetEnvironmentVariable("POPROSHAYKA_LEGACY_PUBLICATIONS_CAPTURE");
        if (!string.IsNullOrEmpty(capture))
        {
            await File.WriteAllLinesAsync(capture, transcript);
        }

        Assert.That(transcript, Is.EqualTo(LegacyPublications), "Legacy publications differ");
    }

    private static IChatPlatform RecordingPlatform(ChannelKey channel, List<Publication> publications)
    {
        var platform = Substitute.For<IChatPlatform>();
        platform.Id.Returns(channel.Platform);
        platform.IsEnabled.Returns(true);
        platform.IsConnected.Returns(true);
        platform.ConfiguredChannel.Returns(channel.ChannelId);
        platform.DisplayName.Returns(channel.ChannelId);
        platform.Decorations.Returns(NullChatDecorations.Instance);
        var streamStatus = Substitute.For<IStreamStatus>();
        streamStatus.CurrentStatus.Returns(StreamStatus.Offline);
        streamStatus.GetSnapshot().Returns(new StreamStatusSnapshot(StreamStatus.Offline, null, null));
        platform.StreamStatus.Returns(streamStatus);
        platform.Messenger.Returns(new PublicationRecorder(channel, publications));
        return platform;
    }

    private static ChatMessage Message(ChannelKey channel, string id, string text, bool isBot = false) =>
        new(channel.Platform, channel.ChannelId, id, isBot ? "bot" : "viewer", isBot ? "Bot" : "Viewer",
            isBot ? "Bot" : "Viewer", text, [], [], false, false, false, false, isBot,
            ChannelId: channel.ChannelId, ChatSessionId: ChatId(channel), Origin: new(channel, ChatId(channel)));

    private static string ChatId(ChannelKey channel) =>
        channel.Platform == StreamingPlatform.Twitch ? channel.ChannelId : $"{channel.ChannelId}-chat";

    private sealed record Publication(ChannelKey Channel, string Chat, string Text, CommandResponseMark? Mark);

    private sealed class PublicationRecorder(ChannelKey channel, List<Publication> publications) : IPlatformMessenger
    {
        private static readonly Task<ChatAccountSendResult> Delivered =
            Task.FromResult(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent));

        public ChatEnqueueResult Send(string text, CommandResponseMark? commandResponse = null,
            ChatSendCategory category = ChatSendCategory.None, ChatOrigin? origin = null)
        {
            publications.Add(new(origin?.Channel ?? channel, origin?.ChatId ?? ChatId(channel), text, commandResponse));
            return ChatEnqueueResult.Queued;
        }

        public TrackedChatSend SendTracked(string text, ChatSendCategory category, CommandResponseMark? commandResponse) =>
            new(Send(text, commandResponse, category, origin: null), Delivered);

#if !LEGACY_PUBLICATION_BASELINE
        public TrackedChatSend SendTrackedTo(
            ChatOrigin origin, string text, ChatSendCategory category, CommandResponseMark? commandResponse) =>
            new(Send(text, commandResponse, category, origin), Delivered);
#endif

        public void Reply(string replyToMessageId, string callerDisplayName, string text,
            CommandResponseMark? commandResponse = null, ChatSendCategory category = ChatSendCategory.None, ChatOrigin? origin = null) =>
            Send(text, commandResponse, category, origin);

        public void Whisper(string toUserId, string fallbackReplyToMessageId, string callerDisplayName, string text,
            CommandResponseMark? commandResponse = null, ChatSendCategory category = ChatSendCategory.None, ChatOrigin? origin = null) =>
            throw new InvalidOperationException("The legacy publication scenario sent an unexpected whisper.");
    }

    private sealed class OverlayCapture : MemoryStream
    {
        public const string End = "legacy-publication-parity-end";
        public TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IEnumerable<string> Media => Encoding.UTF8.GetString(ToArray()).Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonDocument.Parse(line[6..]))
            .Select(document =>
            {
                using (document)
                {
                    var message = document.RootElement;
                    return message.TryGetProperty("overlayImage", out var image) && image.ValueKind == JsonValueKind.Object
                        ? $"overlay | {message.GetProperty("message").GetString()} | {image.GetProperty("id").GetString()}" : null;
                }
            }).OfType<string>();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            if (Encoding.UTF8.GetString(buffer.Span).Contains(End, StringComparison.Ordinal))
                Complete.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}

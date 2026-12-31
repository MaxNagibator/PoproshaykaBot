using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Chat.Handlers;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Di;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Statistics;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Infrastructure.Logging;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Tests.Debugging;
using PoproshaykaBot.Core.Tests.Fakes;
using PoproshaykaBot.Core.Tests.Polls;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Twitch.GameArt;
using PoproshaykaBot.Core.Update;
using PoproshaykaBot.Core.Users.Avatars;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Grpc.Core;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;

namespace PoproshaykaBot.Core.Tests.YouTube.Chat;

[TestFixture]
public sealed class YouTubeChatIngestionReadSessionTests : YouTubeChatIngestionTestFixture
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task ChangedSession_DropsBatchOrErrorFromPreviousBotEvenOnSameBroadcast(bool failed)
    {
        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);
        var count = 0;
        var stream = new FakeStreamClient(_ =>
        {
            if (++count == 1)
            {
                _sessionContext.Begin(new(ChannelId, ChannelId, "UCviewer1", "New", Generation: 2));
                if (failed)
                {
                    throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "old stream");
                }
            }

            return [new([TextItem("message", _clock.UtcNow.AddSeconds(1), "hello")], "token", TimeSpan.FromSeconds(5), null)];
        });
        using var ingestion = CreateIngestion(stream, Substitute.For<IYouTubeLiveChatPollingClient>());
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(received, Is.Empty);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(received.Single().Message.Message, Is.EqualTo("hello"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ChangedSession_RestartsOpenStreamWithoutMixingMessages(bool duringBatch)
    {
        var first = new ControlledStreamClient();
        var second = new ControlledStreamClient();
        var calls = 0;
        var router = new RoutedStreamClient(_ => ++calls == 1 ? first : second);
        using var ingestion = CreateIngestion(router, Substitute.For<IYouTubeLiveChatPollingClient>());
        var received = new List<string>();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ChangeBot() => _sessionContext.Begin(new(ChannelId, ChannelId, "UCnext", "New", Generation: 2));
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(e =>
        {
            received.Add(e.Message.Message);
            if (e.Message.Message == "first")
            {
                ChangeBot();
            }
            else if (e.Message.Message == "new")
            {
                delivered.TrySetResult();
            }
        });

        var progress = new Progress<string>();
        await ingestion.StartAsync(progress, CancellationToken.None);
        try
        {
            await first.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var now = _clock.UtcNow.AddSeconds(1);
            if (duringBatch)
            {
                await first.Batches.Writer.WriteAsync(new(
                    [TextItem("1", now, "first"), TextItem("2", now, "stale")], "old", TimeSpan.FromSeconds(5), null));
            }
            else
            {
                ChangeBot();
            }

            await first.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await second.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            YouTubeLiveChatItem[] replay = duringBatch
                ? [TextItem("1", now, "first"), TextItem("2", now, "new")]
                : [TextItem("2", now, "new")];
            await second.Batches.Writer.WriteAsync(new(replay, "new", TimeSpan.FromSeconds(5), null));
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(received, Is.EqualTo(duringBatch ? new[] { "first", "new" } : new[] { "new" }));
        }
        finally
        {
            await ingestion.StopAsync(progress, CancellationToken.None);
        }
    }

    [Test]
    public async Task Restart_WaitsForPreviousStopToFinishBeforeReading()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = _eventBus.Subscribe<ChatIngestionStopped>(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        var first = new ControlledStreamClient();
        var second = new ControlledStreamClient();
        var calls = 0;
        var router = new RoutedStreamClient(_ => ++calls == 1 ? first : second);
        using var ingestion = CreateIngestion(router, Substitute.For<IYouTubeLiveChatPollingClient>());
        var progress = new Progress<string>();
        await ingestion.StartAsync(progress, CancellationToken.None);
        await first.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = ingestion.StopAsync(progress, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var restart = ingestion.StartAsync(progress, CancellationToken.None);
        var overlapped = restart.IsCompleted || second.FirstMoveNextEntered.Task.IsCompleted;
        release.SetResult();
        await Task.WhenAll(stop, restart);
        await second.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var connected = ingestion.IsConnected;
        await ingestion.StopAsync(progress, CancellationToken.None);

        Assert.That(overlapped, Is.False);
        Assert.That(connected, Is.True);
    }

    [Test]
    public async Task ChatIngestionStarted_And_Stopped_Publish_On_Connect_ChatEnd_And_Stop()
    {
        var started = new List<ChatIngestionStarted>();
        var stopped = new List<ChatIngestionStopped>();
        using var s1 = _eventBus.Subscribe<ChatIngestionStarted>(started.Add);
        using var s2 = _eventBus.Subscribe<ChatIngestionStopped>(stopped.Add);

        var streamClient = new FakeStreamClient(_ =>
        [
            new YouTubeLiveChatBatch(
                [TextItem("live-1", _clock.UtcNow.AddSeconds(1), "hi")],
                "tok-1",
                TimeSpan.FromSeconds(5),
                null),
        ]);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(started, Has.Count.EqualTo(1));
            Assert.That(started[0].Platform, Is.EqualTo(StreamingPlatform.YouTube));
            Assert.That(stopped, Is.Empty);
            Assert.That(ingestion.IsConnected, Is.False);
        });

        await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Has.Count.EqualTo(1));
            Assert.That(stopped[0].Platform, Is.EqualTo(StreamingPlatform.YouTube));
        });
    }

    [Test]
    public async Task Stop_Publishes_Started_Channel_And_Closes_Tracked_Interval()
    {
        var started = new List<ChatIngestionStarted>();
        var stopped = new List<ChatIngestionStopped>();
        using var startedSub = _eventBus.Subscribe<ChatIngestionStarted>(started.Add);
        using var stoppedSub = _eventBus.Subscribe<ChatIngestionStopped>(stopped.Add);
        using var ingestion = CreateIngestion(new FakeStreamClient(_ => [new([], null, TimeSpan.FromSeconds(5), null)]),
            Substitute.For<IYouTubeLiveChatPollingClient>());
        await using var harness = CreatePipelineHarness(ingestion, _streamMonitor);
        var startedAt = _clock.UtcNow;
        await _eventBus.PublishAsync(new BroadcastStarted(
            Guid.NewGuid(), StreamingPlatform.YouTube, ChannelId, null, startedAt, ChannelId: ChannelId));

        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        var openInterval = harness.ActiveStore.Load()!.Platforms.Single().TrackedIntervals!.Single();
        Assert.That(openInterval.EndedAt, Is.Null);
        _clock.UtcNow = startedAt.AddMinutes(2);
        await ingestion.StopAsync(new Progress<string>(), CancellationToken.None);

        var closedInterval = harness.ActiveStore.Load()!.Platforms.Single().TrackedIntervals!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(started.Single().ChannelId, Is.EqualTo(ChannelId));
            Assert.That(stopped.Single().ChannelId, Is.EqualTo(ChannelId));
            Assert.That(closedInterval.StartedAt, Is.EqualTo(startedAt));
            Assert.That(closedInterval.EndedAt, Is.EqualTo(_clock.UtcNow));
        });
    }

    [Test]
    public async Task OfflineAt_On_NonEnded_Batch_Does_Not_Trigger_Broadcast_Refresh_Or_Stop()
    {
        var stopped = new List<ChatIngestionStopped>();
        using var sub = _eventBus.Subscribe<ChatIngestionStopped>(stopped.Add);

        _broadcastClient.ClearReceivedCalls();

        var streamClient = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "no grpc"));
        var pollingClient = new FakePollingClient((_, _) => Task.FromResult(new YouTubeLiveChatBatch(
            [TextItem("live-1", _clock.UtcNow.AddSeconds(1), "still live")],
            "tok-1",
            TimeSpan.FromSeconds(5),
            _clock.UtcNow.AddHours(1))));

        using var ingestion = CreateIngestion(streamClient, pollingClient);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        await _broadcastClient.DidNotReceiveWithAnyArgs().ListActiveBroadcastsAsync(default);
        Assert.That(stopped, Is.Empty);
    }

    [Test]
    public async Task Broadcast_Removal_And_Switch_Cancel_Open_Grpc_Stream_And_Block_Stale_Batches()
    {
        var received = new List<RawChatMessageReceived>();
        var fromBReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new List<ChatIngestionStopped>();
        using var rSub = _eventBus.Subscribe<RawChatMessageReceived>(e =>
        {
            received.Add(e);

            if (e.Message.Message == "from B")
            {
                fromBReceived.TrySetResult();
            }
        });
        using var sSub = _eventBus.Subscribe<ChatIngestionStopped>(e =>
        {
            stopped.Add(e);
            stoppedSignal.TrySetResult();
        });

        var source = new MutableBroadcastSource
        {
            CurrentBroadcast = new("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow),
        };

        var streamA = new ControlledStreamClient();
        var streamB = new ControlledStreamClient();
        var router = new RoutedStreamClient(chatId => chatId == "chat-a" ? streamA : streamB);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(router, pollingClient, source);

        await ingestion.StartAsync(new Progress<string>(_ => { }), CancellationToken.None);
        await streamA.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        source.CurrentBroadcast = null;
        await _eventBus.PublishAsync(new YouTubeActiveBroadcastChanged(null), CancellationToken.None);
        await streamA.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stoppedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await streamA.Batches.Writer.WriteAsync(new([], "tok-ignored", TimeSpan.FromSeconds(5), null));
        streamA.Batches.Writer.TryComplete();

        Assert.Multiple(() =>
        {
            Assert.That(streamA.Closed.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(stopped, Has.Count.EqualTo(1));
            Assert.That(ingestion.IsConnected, Is.False);
            Assert.That(received, Is.Empty);
        });

        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        source.CurrentBroadcast = broadcastB;
        await _eventBus.PublishAsync(new YouTubeActiveBroadcastChanged(broadcastB), CancellationToken.None);

        await streamB.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await streamB.Batches.Writer.WriteAsync(new(
            [TextItem("b-1", _clock.UtcNow.AddSeconds(1), "from B")],
            "tok-b",
            TimeSpan.FromSeconds(5),
            null));

        await fromBReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(received.Select(static r => r.Message.Message), Is.EqualTo(new[] { "from B" }));

        var staleBatchArrivedAfterSwitch = new YouTubeLiveChatBatch(
            [TextItem("stale-from-b", _clock.UtcNow.AddSeconds(2), "stale after remove")],
            "tok-b2",
            TimeSpan.FromSeconds(5),
            null);
        source.CurrentBroadcast = null;
        await _eventBus.PublishAsync(new YouTubeActiveBroadcastChanged(null), CancellationToken.None);
        await streamB.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        streamB.Batches.Writer.TryWrite(staleBatchArrivedAfterSwitch);
        streamB.Batches.Writer.TryComplete();

        await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);

        Assert.That(received.Select(static r => r.Message.Message), Is.EqualTo(new[] { "from B" }));
    }

    [Test]
    public async Task Stale_Grpc_And_Rest_Batches_Are_Not_Published_When_Broadcast_Cleared_Before_Processing()
    {
        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);

        var source = new MutableBroadcastSource
        {
            CurrentBroadcast = new("vid-1", ChannelId, "YTBroadcaster", "chat-1", "Live", _clock.UtcNow),
        };

        var grpcCall = 0;
        var streamClient = new FakeStreamClient(_ =>
        {
            grpcCall++;

            if (grpcCall == 1)
            {
                source.CurrentBroadcast = null;
                return
                [
                    new YouTubeLiveChatBatch(
                        [TextItem("stale-grpc", _clock.UtcNow.AddSeconds(1), "from-disabled-chat")],
                        "tok-1",
                        TimeSpan.FromSeconds(5),
                        null),
                ];
            }

            throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "no grpc");
        });

        var pollingClient = new FakePollingClient((_, _) =>
        {
            source.CurrentBroadcast = null;
            return Task.FromResult(new YouTubeLiveChatBatch(
                [TextItem("stale-rest", _clock.UtcNow.AddSeconds(2), "stale rest message")],
                "tok-rest",
                TimeSpan.FromSeconds(5),
                null));
        });

        using var ingestion = CreateIngestion(streamClient, pollingClient, source);

        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        source.CurrentBroadcast = new("vid-1", ChannelId, "YTBroadcaster", "chat-1", "Live", _clock.UtcNow);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        source.CurrentBroadcast = new("vid-1", ChannelId, "YTBroadcaster", "chat-1", "Live", _clock.UtcNow);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.That(received, Is.Empty);
    }

    [Test]
    public async Task Direct_Broadcast_Switch_With_Session_Transition_Delay_Keeps_Chat_Statistics_Isolated_Per_Broadcast()
    {
        var selectionStore = new InMemoryYouTubeBroadcastSelectionStore();
        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        using var monitor = new YouTubeStreamMonitor(
            _broadcastClient,
            resolver,
            selectionStore,
            _authService,
            _settingsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeStreamMonitor>.Instance);

        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns([broadcastA, broadcastB]);

        var streamA = new ControlledStreamClient();
        var streamB = new ControlledStreamClient();
        var router = new RoutedStreamClient(chatId => chatId == "chat-a" ? streamA : streamB);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(router, pollingClient, monitor);
        await using var pipelineHarness = CreatePipelineHarness(ingestion, monitor);

        var transitionGateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTransitionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onlineGateSub = _eventBus.Subscribe<StreamWentOnline>(async (e, _) =>
        {
            if (e.Stream?.Id == "vid-b")
            {
                transitionGateEntered.TrySetResult();
                await releaseTransitionGate.Task.ConfigureAwait(false);
            }
        });
        using var startedSub = _eventBus.Subscribe<BroadcastStarted>(e =>
        {
            if (e.Stream?.Id == "vid-b")
            {
                startedB.TrySetResult();
            }
        });

        selectionStore.SelectBroadcast(ChannelId, "vid-a");
        await monitor.RefreshLiveSnapshotAsync();
        await ingestion.StartAsync(new Progress<string>(_ => { }), CancellationToken.None);

        try
        {
            await streamA.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await streamA.Batches.Writer.WriteAsync(new(
                [
                    TextItem("a-1", _clock.UtcNow.AddSeconds(1), "hello A1"),
                    TextItem("a-2", _clock.UtcNow.AddSeconds(2), "hello A2"),
                ],
                "tok-a1",
                TimeSpan.FromSeconds(5),
                null));
            await WaitUntilAsync(() => ingestion.CaptureDiagnostics().ReceivedMessages == 2);

            selectionStore.SelectBroadcast(ChannelId, "vid-b");
            var switchTask = monitor.RefreshLiveSnapshotAsync();

            await transitionGateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await streamA.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(streamB.FirstBatchYielded.Task.IsCompleted, Is.False);
                Assert.That(monitor.CurrentBroadcast, Is.Null);
                Assert.That(pipelineHarness.Aggregator.CurrentBroadcastId, Is.Not.Null);
            });

            releaseTransitionGate.TrySetResult();
            await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
            await startedB.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await streamB.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            _clock.UtcNow = _clock.UtcNow.AddSeconds(10);
            await streamB.Batches.Writer.WriteAsync(new(
                [
                    TextItem("b-1", _clock.UtcNow.AddSeconds(1), "hello B1"),
                    TextItem("b-2", _clock.UtcNow.AddSeconds(2), "hello B2"),
                    TextItem("b-3", _clock.UtcNow.AddSeconds(3), "hello B3"),
                ],
                "tok-b1",
                TimeSpan.FromSeconds(5),
                null));
            await WaitUntilAsync(() => ingestion.CaptureDiagnostics().ReceivedMessages == 5);

            _broadcastClient.GetVideoLiveSampleAsync("vid-b", Arg.Any<CancellationToken>())
                .Returns(new YouTubeVideoLiveSample("vid-b", "Broadcast B", _clock.UtcNow, _clock.UtcNow.AddSeconds(5), 0));
            _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<YouTubeBroadcastSummary>());
            await monitor.RefreshLiveSnapshotAsync();

            await WaitUntilAsync(() => pipelineHarness.CompletedSessions.Count == 2);

            var sessionA = pipelineHarness.CompletedSessions[0];
            var sessionB = pipelineHarness.CompletedSessions[1];
            Assert.Multiple(() =>
            {
                Assert.That(sessionA.Platforms.Single().StreamId, Is.EqualTo("vid-a"));
                Assert.That(sessionA.MessageCount, Is.EqualTo(2));
                Assert.That(sessionB.Platforms.Single().StreamId, Is.EqualTo("vid-b"));
                Assert.That(sessionB.MessageCount, Is.EqualTo(3));
            });
        }
        finally
        {
            releaseTransitionGate.TrySetResult();
            streamA.Batches.Writer.TryComplete();
            streamB.Batches.Writer.TryComplete();
            await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);
        }
    }

    [Test]
    public async Task Direct_Broadcast_Switch_Drains_InFlight_Batch_And_IngestionStop_Before_Next_Session_Starts()
    {
        var selectionStore = new InMemoryYouTubeBroadcastSelectionStore();
        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        using var monitor = new YouTubeStreamMonitor(
            _broadcastClient,
            resolver,
            selectionStore,
            _authService,
            _settingsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeStreamMonitor>.Instance);

        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns([broadcastA, broadcastB]);

        var streamA = new ControlledStreamClient();
        var streamB = new ControlledStreamClient();
        var router = new RoutedStreamClient(chatId => chatId == "chat-a" ? streamA : streamB);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(router, pollingClient, monitor);
        await using var pipelineHarness = CreatePipelineHarness(ingestion, monitor);

        var inFlightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycleTrace = new List<string>();

        using var rawGateSub = _eventBus.Subscribe<RawChatMessageReceived>(async (e, _) =>
        {
            lifecycleTrace.Add($"RAW:{e.Message.Message}");

            if (e.Message.Message == "a-inflight-1")
            {
                inFlightEntered.TrySetResult();
                await releaseInFlight.Task.ConfigureAwait(false);
            }
        });
        using var stoppedSub = _eventBus.Subscribe<ChatIngestionStopped>(_ => lifecycleTrace.Add("INGESTION_STOPPED"));
        using var startedSub = _eventBus.Subscribe<BroadcastStarted>(e => lifecycleTrace.Add($"BROADCAST_STARTED:{e.Stream?.Id}"));

        selectionStore.SelectBroadcast(ChannelId, "vid-a");
        await monitor.RefreshLiveSnapshotAsync();
        await ingestion.StartAsync(new Progress<string>(_ => { }), CancellationToken.None);

        try
        {
            await streamA.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await streamA.Batches.Writer.WriteAsync(new(
                [
                    TextItem("a-1", _clock.UtcNow.AddSeconds(1), "a-inflight-1"),
                    TextItem("a-2", _clock.UtcNow.AddSeconds(2), "a-inflight-2"),
                ],
                "tok-a1",
                TimeSpan.FromSeconds(5),
                null));

            await inFlightEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            selectionStore.SelectBroadcast(ChannelId, "vid-b");
            var switchTask = monitor.RefreshLiveSnapshotAsync();

            await Task.Delay(50);

            Assert.Multiple(() =>
            {
                Assert.That(switchTask.IsCompleted, Is.False);
                Assert.That(lifecycleTrace, Does.Not.Contain("BROADCAST_STARTED:vid-b"));
            });

            releaseInFlight.TrySetResult();
            await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
            await streamB.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            _clock.UtcNow = _clock.UtcNow.AddSeconds(10);
            await streamB.Batches.Writer.WriteAsync(new(
                [TextItem("b-1", _clock.UtcNow.AddSeconds(1), "b-only-1")],
                "tok-b1",
                TimeSpan.FromSeconds(5),
                null));
            await WaitUntilAsync(() => lifecycleTrace.Contains("RAW:b-only-1"));

            _broadcastClient.GetVideoLiveSampleAsync("vid-b", Arg.Any<CancellationToken>())
                .Returns(new YouTubeVideoLiveSample("vid-b", "Broadcast B", _clock.UtcNow, _clock.UtcNow.AddSeconds(5), 0));
            _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<YouTubeBroadcastSummary>());
            await monitor.RefreshLiveSnapshotAsync();

            await WaitUntilAsync(() => pipelineHarness.CompletedSessions.Count == 2);

            var stoppedIndex = lifecycleTrace.IndexOf("INGESTION_STOPPED");
            var startedBIndex = lifecycleTrace.IndexOf("BROADCAST_STARTED:vid-b");
            Assert.Multiple(() =>
            {
                Assert.That(stoppedIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(startedBIndex, Is.GreaterThan(stoppedIndex));
                Assert.That(lifecycleTrace, Does.Not.Contain("RAW:a-inflight-2"));
                Assert.That(pipelineHarness.CompletedSessions[0].Platforms.Single().StreamId, Is.EqualTo("vid-a"));
                Assert.That(pipelineHarness.CompletedSessions[0].MessageCount, Is.EqualTo(1));
                Assert.That(pipelineHarness.CompletedSessions[1].Platforms.Single().StreamId, Is.EqualTo("vid-b"));
                Assert.That(pipelineHarness.CompletedSessions[1].MessageCount, Is.EqualTo(1));
            });
        }
        finally
        {
            releaseInFlight.TrySetResult();
            streamA.Batches.Writer.TryComplete();
            streamB.Batches.Writer.TryComplete();
            await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);
        }
    }

    [Test]
    public async Task LiveChatEnded_During_Concurrent_Monitor_Switch_Does_Not_Deadlock()
    {
        var selectionStore = new InMemoryYouTubeBroadcastSelectionStore();
        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        using var monitor = new YouTubeStreamMonitor(
            _broadcastClient,
            resolver,
            selectionStore,
            _authService,
            _settingsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeStreamMonitor>.Instance);

        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns([broadcastA, broadcastB]);
        _broadcastClient.GetVideoLiveSampleAsync("vid-a", Arg.Any<CancellationToken>())
            .Returns(new YouTubeVideoLiveSample("vid-a", "Broadcast A", _clock.UtcNow, null, 10));
        _broadcastClient.GetVideoLiveSampleAsync("vid-b", Arg.Any<CancellationToken>())
            .Returns(new YouTubeVideoLiveSample("vid-b", "Broadcast B", _clock.UtcNow, null, 20));

        selectionStore.SelectBroadcast(ChannelId, "vid-a");
        await monitor.RefreshLiveSnapshotAsync();

        var chatAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChatA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamA = new GateThrowStreamClient(chatAEntered, releaseChatA, () =>
            new YouTubeApiException(YouTubeApiErrorKind.LiveChatEnded, "ended", "liveChatEnded"));
        var streamB = new ControlledStreamClient();
        var router = new RoutedStreamClient(chatId => chatId == "chat-a" ? streamA : streamB);
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(router, pollingClient, monitor);
        await ingestion.StartAsync(new Progress<string>(_ => { }), CancellationToken.None);

        try
        {
            await chatAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            selectionStore.SelectBroadcast(ChannelId, "vid-b");
            var switchTask = monitor.RefreshLiveSnapshotAsync();

            releaseChatA.TrySetResult();

            await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
            await streamB.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(monitor.CurrentBroadcast?.VideoId, Is.EqualTo("vid-b"));
            await _broadcastClient.DidNotReceive().GetVideoLiveSampleAsync("vid-b", Arg.Any<CancellationToken>());
        }
        finally
        {
            releaseChatA.TrySetResult();
            streamB.Batches.Writer.TryComplete();
            await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);
        }
    }

    [Test]
    public async Task Direct_Broadcast_Switch_During_Rest_Polling_Sleep_Wakes_And_Stops_Ingestion_Before_Next_Session()
    {
        var selectionStore = new InMemoryYouTubeBroadcastSelectionStore();
        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        using var monitor = new YouTubeStreamMonitor(
            _broadcastClient,
            resolver,
            selectionStore,
            _authService,
            _settingsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeStreamMonitor>.Instance);

        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns([broadcastA, broadcastB]);

        var streamClient = new FakeStreamClient(_ =>
            throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2 blocked"));

        var restAPollCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restBPollCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollingClient = new FakePollingClient((liveChatId, _) =>
        {
            if (liveChatId == "chat-a")
            {
                restAPollCompleted.TrySetResult();
                return Task.FromResult(new YouTubeLiveChatBatch(
                    [TextItem("rest-a1", _clock.UtcNow.AddSeconds(1), "from rest A")],
                    "tok-a",
                    TimeSpan.FromSeconds(30),
                    null));
            }

            restBPollCompleted.TrySetResult();
            return Task.FromResult(new YouTubeLiveChatBatch(
                [TextItem("rest-b1", _clock.UtcNow.AddSeconds(1), "from rest B")],
                "tok-b",
                TimeSpan.FromSeconds(30),
                null));
        });

        using var ingestion = CreateIngestion(streamClient, pollingClient, monitor);
        await using var pipelineHarness = CreatePipelineHarness(ingestion, monitor);

        var lifecycleTrace = new List<string>();
        using var stoppedSub = _eventBus.Subscribe<ChatIngestionStopped>(_ => lifecycleTrace.Add("INGESTION_STOPPED"));
        using var startedSub = _eventBus.Subscribe<BroadcastStarted>(e => lifecycleTrace.Add($"BROADCAST_STARTED:{e.Stream?.Id}"));

        selectionStore.SelectBroadcast(ChannelId, "vid-a");
        await monitor.RefreshLiveSnapshotAsync();
        await ingestion.StartAsync(new Progress<string>(_ => { }), CancellationToken.None);

        try
        {
            await restAPollCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => ingestion.CaptureDiagnostics().ReceivedMessages == 1);

            await Task.Delay(50);

            _clock.UtcNow = _clock.UtcNow.AddSeconds(5);
            selectionStore.SelectBroadcast(ChannelId, "vid-b");
            await monitor.RefreshLiveSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(5));

            await restBPollCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => ingestion.CaptureDiagnostics().ReceivedMessages == 2);

            _broadcastClient.GetVideoLiveSampleAsync("vid-b", Arg.Any<CancellationToken>())
                .Returns(new YouTubeVideoLiveSample("vid-b", "Broadcast B", _clock.UtcNow, _clock.UtcNow.AddSeconds(5), 0));
            _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<YouTubeBroadcastSummary>());
            await monitor.RefreshLiveSnapshotAsync();

            await WaitUntilAsync(() => pipelineHarness.CompletedSessions.Count == 2);

            var stoppedIndex = lifecycleTrace.IndexOf("INGESTION_STOPPED");
            var startedBIndex = lifecycleTrace.IndexOf("BROADCAST_STARTED:vid-b");
            Assert.Multiple(() =>
            {
                Assert.That(stoppedIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(startedBIndex, Is.GreaterThan(stoppedIndex));
                Assert.That(pipelineHarness.CompletedSessions[0].Platforms.Single().StreamId, Is.EqualTo("vid-a"));
                Assert.That(pipelineHarness.CompletedSessions[0].MessageCount, Is.EqualTo(1));
                Assert.That(pipelineHarness.CompletedSessions[1].Platforms.Single().StreamId, Is.EqualTo("vid-b"));
                Assert.That(pipelineHarness.CompletedSessions[1].MessageCount, Is.EqualTo(1));
            });
        }
        finally
        {
            await ingestion.StopAsync(new Progress<string>(_ => { }), CancellationToken.None);
        }
    }

    [Test]
    public async Task InvalidPageToken_After_Broadcast_Switch_Does_Not_Publish_Gap_For_Stale_Broadcast()
    {
        var gaps = new List<ChatReadingGapDetected>();
        using var gSub = _eventBus.Subscribe<ChatReadingGapDetected>(gaps.Add);

        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        var source = new MutableBroadcastSource { CurrentBroadcast = broadcastA };

        var streamClient = new FakeStreamClient(_ =>
        {
            source.CurrentBroadcast = broadcastB;
            throw new YouTubeApiException(YouTubeApiErrorKind.InvalidPageToken, "expired", "pageTokenInvalid");
        });
        var pollingClient = new FakePollingClient((_, _) =>
            Task.FromResult(new YouTubeLiveChatBatch([], null, TimeSpan.FromSeconds(5), null)));

        using var ingestion = CreateIngestion(streamClient, pollingClient, source);

        var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(delay, Is.EqualTo(TimeSpan.Zero));
            Assert.That(gaps, Is.Empty);
            Assert.That(ingestion.CaptureDiagnostics().GapCount, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Delayed_Broadcast_Switch_Does_Not_Stop_New_Ingestion_Or_Drop_Its_Held_Echo()
    {
        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "Channel", "chat-a", "A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "Channel", "chat-b", "B", _clock.UtcNow);
        var source = new MutableBroadcastSource { CurrentBroadcast = broadcastA };
        var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCancel = new ManualResetEventSlim();
        var streamA = new ControlledStreamClient(onCancel: () =>
        {
            cancelEntered.TrySetResult();
            releaseCancel.Wait();
        });
        var streamB = new ControlledStreamClient(waitForFirstBatch: true);
        var tracker = new YouTubeSentMessageTracker();
        using var send = tracker.BeginInFlightSend("chat-b", "held echo");
        var heldEcho = TextItem("held-b", _clock.UtcNow.AddSeconds(1), "held echo") with
        {
            Author = new("UCbot0000000000000000001", "YTBot", true, false, false, false),
        };
        Assert.That(streamB.Batches.Writer.TryWrite(new(
            [heldEcho, TextItem("ready-b", _clock.UtcNow.AddSeconds(1), "ready")],
            "tok-b", TimeSpan.FromSeconds(5), null)), Is.True);

        var stopped = new List<ChatIngestionStopped>();
        var readyB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveredEcho = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stoppedSub = _eventBus.Subscribe<ChatIngestionStopped>(stopped.Add);
        using var messageSub = _eventBus.Subscribe<RawChatMessageReceived>(e =>
        {
            if (e.Message.Id == "ready-b")
            {
                readyB.TrySetResult();
            }
            if (e.Message.Id == "held-b")
            {
                deliveredEcho.TrySetResult();
            }
        });
        using var ingestion = CreateIngestion(
            new RoutedStreamClient(chatId => chatId == "chat-a" ? streamA : streamB),
            Substitute.For<IYouTubeLiveChatPollingClient>(), source, tracker);
        var progress = new Progress<string>();
        await ingestion.StartAsync(progress, CancellationToken.None);
        Task? switchTask = null;
        try
        {
            await streamA.FirstBatchYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            source.CurrentBroadcast = broadcastB;
            switchTask = _eventBus.PublishAsync(new YouTubeActiveBroadcastChanged(broadcastB));
            await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            streamA.Batches.Writer.TryComplete();
            await readyB.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(deliveredEcho.Task.IsCompleted, Is.False);

            releaseCancel.Set();
            await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
            send.CompleteUncertain();
            Assert.That(stopped, Has.Count.EqualTo(1), "Только приём A должен остановиться");
            await deliveredEcho.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseCancel.Set();
            if (switchTask is not null)
            {
                await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            await ingestion.StopAsync(progress, CancellationToken.None);
        }
    }

    [Test]
    public async Task Direct_Broadcast_Switch_With_Connected_YouTube_Bot_Delivers_Start_Notification_Without_Leaking_Stop_To_Next_Chat()
    {
        var selectionStore = new InMemoryYouTubeBroadcastSelectionStore();
        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        using var monitor = new YouTubeStreamMonitor(
            _broadcastClient,
            resolver,
            selectionStore,
            _authService,
            _settingsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeStreamMonitor>.Instance);

        var broadcastA = new YouTubeBroadcastSummary("vid-a", ChannelId, "YTBroadcaster", "chat-a", "Broadcast A", _clock.UtcNow);
        var broadcastB = new YouTubeBroadcastSummary("vid-b", ChannelId, "YTBroadcaster", "chat-b", "Broadcast B", _clock.UtcNow);
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>()).Returns([broadcastA, broadcastB]);

        var sentMessages = new List<(string LiveChatId, string Text)>();
        var firstStartSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStartSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendClient = Substitute.For<IYouTubeLiveChatSendClient>();
        sendClient.InsertMessageAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<YouTubeQuotaPriority>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var chatId = callInfo.ArgAt<string>(0);
                var text = callInfo.ArgAt<string>(1);
                lock (sentMessages)
                {
                    sentMessages.Add((chatId, text));
                }

                if (chatId == "chat-a" && text == "Старт")
                {
                    firstStartSent.TrySetResult();
                }
                else if (chatId == "chat-b" && text == "Старт")
                {
                    secondStartSent.TrySetResult();
                }

                return Task.FromResult(new YouTubeInsertMessageResult($"sent-{Guid.NewGuid():N}", _clock.UtcNow));
            });

        var targetChannel = new FakeTargetChannelProvider(ChannelId);
        using var youtubeMessenger = new YouTubeMessenger(
            sendClient,
            monitor,
            targetChannel,
            _quotaGovernor,
            new YouTubeSentMessageTracker(),
            new CommandResponseTracker(_clock),
            _clock,
            NullLogger<YouTubeMessenger>.Instance);
        await youtubeMessenger.StartAsync(new Progress<string>(), CancellationToken.None);

        try
        {
            var youtubePlatform = new YouTubeChatPlatform(
                monitor,
                _sessionContext,
                monitor,
                youtubeMessenger,
                _settingsStore,
                _accountsStore,
                targetChannel);
            var registry = new ChatPlatformRegistry([youtubePlatform]);
            var broadcastMessenger = new BroadcastMessenger(registry, NullLogger<BroadcastMessenger>.Instance);

            var settings = new AppSettings();
            settings.Twitch.AutoBroadcast.AutoBroadcastEnabled = false;
            settings.Twitch.AutoBroadcast.StreamStatusNotificationsEnabled = true;
            settings.Twitch.AutoBroadcast.StreamStartMessage = "Старт";
            settings.Twitch.AutoBroadcast.StreamStopMessage = "Стоп";
            var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
            settingsManager.Current.Returns(settings);

            var historyStore = new BroadcastHistoryStore(
                NullLogger<BroadcastHistoryStore>.Instance,
                Path.Combine(_directory, $"broadcasts-{Guid.NewGuid():N}.json"),
                Path.Combine(_directory, $"sessions-{Guid.NewGuid():N}.json"));
            var activeStore = new ActiveBroadcastStore(
                historyStore,
                NullLogger<ActiveBroadcastStore>.Instance,
                Path.Combine(_directory, $"active-{Guid.NewGuid():N}.json"),
                Path.Combine(_directory, $"legacy-active-{Guid.NewGuid():N}.json"));
            var draftCoordinator = new BroadcastDraftCoordinator(
                historyStore,
                activeStore,
                targetChannel,
                _clock,
                NullLogger<BroadcastDraftCoordinator>.Instance);
            using var aggregator = new BroadcastAggregator(
                _eventBus,
                draftCoordinator,
                targetChannel,
                _clock,
                NullLogger<BroadcastAggregator>.Instance);

            var targetsProvider = Substitute.For<IBroadcastPlatformTargetsProvider>();
            targetsProvider.GetTargetPlatforms().Returns(new HashSet<StreamingPlatform> { StreamingPlatform.YouTube });
            using var statusHandler = new StreamStatusBroadcastHandler(
                Substitute.For<IBroadcastScheduler>(),
                broadcastMessenger,
                aggregator,
                targetsProvider,
                targetChannel,
                settingsManager,
                _eventBus,
                NullLogger<StreamStatusBroadcastHandler>.Instance);

            await _eventBus.PublishAsync(new PlatformConnectionChanged(StreamingPlatform.YouTube, BotLifecyclePhase.Connected));

            selectionStore.SelectBroadcast(ChannelId, "vid-a");
            await monitor.RefreshLiveSnapshotAsync();
            await firstStartSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            selectionStore.SelectBroadcast(ChannelId, "vid-b");
            await monitor.RefreshLiveSnapshotAsync();
            await secondStartSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await youtubeMessenger.StopAsync(new Progress<string>(), CancellationToken.None);

            List<(string LiveChatId, string Text)> snapshot;
            lock (sentMessages)
            {
                snapshot = [.. sentMessages];
            }

            Assert.Multiple(() =>
            {
                Assert.That(snapshot, Does.Contain(("chat-a", "Старт")));
                Assert.That(snapshot, Does.Contain(("chat-b", "Старт")));
                Assert.That(snapshot, Does.Not.Contain(("chat-b", "Стоп")));
            });
        }
        finally
        {
            await youtubeMessenger.StopAsync(new Progress<string>(), CancellationToken.None);
            youtubeMessenger.Dispose();
        }
    }

    private PipelineHarness CreatePipelineHarness(
        YouTubeChatIngestionService ingestion,
        YouTubeStreamMonitor monitor)
    {
        var targetChannel = new FakeTargetChannelProvider(ChannelId);
        var settings = new AppSettings();
        settings.Twitch.Messages.WelcomeEnabled = false;
        settings.Twitch.AutoBroadcast.StreamStatusNotificationsEnabled = false;
        var settingsManager = Substitute.For<SettingsManager>(NullLogger<SettingsManager>.Instance, null);
        settingsManager.Current.Returns(settings);

        var obsChatStore = new ObsChatStore(_eventBus, NullLogger<ObsChatStore>.Instance, Path.Combine(_directory, $"obs-{Guid.NewGuid():N}.json"));
        var commandSettingsStore = new CommandSettingsStore(null, Path.Combine(_directory, $"commands-{Guid.NewGuid():N}.json"));
        var audienceTracker = new AudienceTracker(settingsManager);
        var commandProcessor = new ChatCommandProcessor([], commandSettingsStore, new(_clock), NullLogger<ChatCommandProcessor>.Instance);
        var youtubePlatform = new YouTubeChatPlatform(
            monitor,
            _sessionContext,
            monitor,
            Substitute.For<IPlatformMessenger>(),
            _settingsStore,
            _accountsStore,
            targetChannel);
        var registry = new ChatPlatformRegistry([youtubePlatform]);
        var channels = new PlatformChannelRegistry();
        var pipelineHandler = new ChatPipelineHandler(
            registry,
            channels,
            settingsManager,
            obsChatStore,
            commandSettingsStore,
            audienceTracker,
            commandProcessor,
            new(_clock),
            _eventBus,
            NullLogger<ChatPipelineHandler>.Instance);

        var historyStore = new BroadcastHistoryStore(
            NullLogger<BroadcastHistoryStore>.Instance,
            Path.Combine(_directory, $"broadcasts-{Guid.NewGuid():N}.json"),
            Path.Combine(_directory, $"sessions-{Guid.NewGuid():N}.json"));
        var activeStore = new ActiveBroadcastStore(
            historyStore,
            NullLogger<ActiveBroadcastStore>.Instance,
            Path.Combine(_directory, $"active-{Guid.NewGuid():N}.json"),
            Path.Combine(_directory, $"legacy-active-{Guid.NewGuid():N}.json"));
        var draftCoordinator = new BroadcastDraftCoordinator(
            historyStore,
            activeStore,
            targetChannel,
            _clock,
            NullLogger<BroadcastDraftCoordinator>.Instance);
        var aggregator = new BroadcastAggregator(
            _eventBus,
            draftCoordinator,
            targetChannel,
            _clock,
            NullLogger<BroadcastAggregator>.Instance);
        var statsHandler = new StreamSessionStatisticsHandler(
            Substitute.For<IBroadcastMessenger>(),
            aggregator,
            draftCoordinator,
            targetChannel,
            settingsManager,
            _clock,
            _eventBus,
            activeStore,
            NullLogger<StreamSessionStatisticsHandler>.Instance);

        return new(pipelineHandler, aggregator, statsHandler, activeStore, _eventBus);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("Timed out waiting for async condition");
    }

    private sealed class PipelineHarness : IAsyncDisposable
    {
        private readonly ChatPipelineHandler _pipelineHandler;
        private readonly StreamSessionStatisticsHandler _statsHandler;
        private readonly IDisposable _completedSubscription;

        public PipelineHarness(
            ChatPipelineHandler pipelineHandler,
            BroadcastAggregator aggregator,
            StreamSessionStatisticsHandler statsHandler,
            ActiveBroadcastStore activeStore,
            IEventBus eventBus)
        {
            _pipelineHandler = pipelineHandler;
            Aggregator = aggregator;
            ActiveStore = activeStore;
            _statsHandler = statsHandler;
            _completedSubscription = eventBus.Subscribe<StreamSessionCompleted>(e => CompletedSessions.Add(e.Broadcast));
        }

        public BroadcastAggregator Aggregator { get; }
        public ActiveBroadcastStore ActiveStore { get; }

        public List<BroadcastRecord> CompletedSessions { get; } = [];

        public async ValueTask DisposeAsync()
        {
            _completedSubscription.Dispose();
            await _statsHandler.DisposeAsync();
            Aggregator.Dispose();
            _pipelineHandler.Dispose();
        }
    }

    private sealed class RoutedStreamClient(Func<string, IYouTubeLiveChatStreamClient> resolve)
        : IYouTubeLiveChatStreamClient
    {
        public IAsyncEnumerable<YouTubeLiveChatBatch> StreamBatchesAsync(
            string liveChatId,
            string? pageToken,
            CancellationToken cancellationToken)
        {
            return resolve(liveChatId).StreamBatchesAsync(liveChatId, pageToken, cancellationToken);
        }
    }

    private sealed class GateThrowStreamClient(
        TaskCompletionSource entered,
        TaskCompletionSource release,
        Func<Exception> createException) : IYouTubeLiveChatStreamClient
    {
        public async IAsyncEnumerable<YouTubeLiveChatBatch> StreamBatchesAsync(
            string liveChatId,
            string? pageToken,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            if (createException() is { } ex)
            {
                throw ex;
            }

            yield break;
        }
    }
}

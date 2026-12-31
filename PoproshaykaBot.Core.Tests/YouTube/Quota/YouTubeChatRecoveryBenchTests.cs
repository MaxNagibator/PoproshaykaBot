using NSubstitute;
using Grpc.Core;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Tests.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.Tests.YouTube.Quota;

[TestFixture, Category("YouTubeQuotaBench")]
public sealed class YouTubeChatRecoveryBenchTests : YouTubeChatIngestionTestFixture
{
    [TestCase(true, 14)]
    [TestCase(false, 13)]
    public async Task Repeated_invalid_token_without_a_cursor_backs_off_until_recovery(bool hadCursor, int expectedCalls)
    {
        var gaps = new List<ChatReadingGapDetected>();
        var received = new List<RawChatMessageReceived>();
        using var gSub = _eventBus.Subscribe<ChatReadingGapDetected>(gaps.Add);
        using var rSub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);
        var initial = hadCursor;
        var recovered = false;
        var failedTokens = new List<string?>();
        var stream = new FakeStreamClient(token =>
        {
            if (initial)
            {
                initial = false;
                return [new([], "expired", TimeSpan.FromSeconds(5), null)];
            }
            if (recovered)
            {
                return [new([TextItem("recovered", _clock.UtcNow, "live")], "fresh", TimeSpan.FromSeconds(5), null)];
            }
            failedTokens.Add(token);
            throw YouTubeErrorClassifier.FromRpcException(
                new RpcException(new(StatusCode.InvalidArgument, "")), "StreamList");
        });
        using var ingestion = CreateIngestion(stream, new FakePollingClient((_, _) => throw new AssertionException("REST")));
        if (hadCursor)
        {
            _clock.UtcNow += await ingestion.RunSingleIterationAsync(CancellationToken.None);
        }
        var endAt = _clock.UtcNow.AddMinutes(10);
        while (_clock.UtcNow < endAt)
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
            _clock.UtcNow += delay;
        }
        await YouTubeQuotaBenchTests.ReportAsync(hadCursor ? "Повторная ошибка после сброса курсора" : "Ошибка без курсора",
            "Текущий", failedTokens.Count, failedTokens.Count * YouTubeQuotaCosts.ChatReadUnits);
        Assert.That(failedTokens.Count, Is.EqualTo(expectedCalls));
        Assert.That(failedTokens[0], Is.EqualTo(hadCursor ? "expired" : null));
        Assert.That(failedTokens.Skip(1), Is.All.Null);
        Assert.That(gaps, Has.Count.EqualTo(hadCursor ? 1 : 0));
        Assert.That(ingestion.CaptureDiagnostics().State, Is.EqualTo(ConnectionState.Reconnecting));
        recovered = true;
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(received.Single().Message.Message, Is.EqualTo("live"));
        Assert.That(ingestion.CaptureDiagnostics().State, Is.EqualTo(ConnectionState.Connected));
    }

    [TestCase("liveChatEnded")]
    [TestCase("liveChatDisabled")]
    [TestCase("liveChatNotFound")]
    [TestCase(nameof(StatusCode.NotFound))]
    [TestCase(nameof(StatusCode.FailedPrecondition))]
    [TestCase("chatEndedEvent")]
    [TestCase("offlineAt")]
    public async Task Stale_broadcast_after_end_does_not_trigger_a_refresh_loop(string reason)
    {
        var source = Substitute.For<IYouTubeActiveBroadcastSource>();
        var active = _streamMonitor.CurrentBroadcast!;
        source.CurrentBroadcast.Returns(_ => active);
        var reads = 0;
        var recovered = false;
        var stream = new FakeStreamClient(_ =>
        {
            reads++;
            if (recovered)
            {
                return [new([TextItem("recovered", _clock.UtcNow, "live")], "cursor", TimeSpan.FromSeconds(5), null)];
            }
            if (reason == "chatEndedEvent")
            {
                var end = TextItem("end", _clock.UtcNow, "") with { Kind = YouTubeLiveChatItemKind.ChatEnded };
                return [new([end], null, TimeSpan.FromSeconds(5), null)];
            }
            if (reason == "offlineAt")
            {
                return [new([], null, TimeSpan.FromSeconds(5), _clock.UtcNow.AddSeconds(-1))];
            }
            if (Enum.TryParse<StatusCode>(reason, out var status))
            {
                throw YouTubeErrorClassifier.FromRpcException(new RpcException(new(status, "")), "StreamList");
            }
            throw new YouTubeApiException(YouTubeApiErrorKind.LiveChatEnded, "ended", reason);
        });
        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);
        using var ingestion = CreateIngestion(stream, new FakePollingClient((_, _) => throw new AssertionException("REST")), source);
        var endAt = _clock.UtcNow.AddMinutes(10);
        while (_clock.UtcNow < endAt)
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
            _clock.UtcNow += delay;
        }
        var refreshes = source.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(source.RefreshLiveSnapshotAsync));
        await YouTubeQuotaBenchTests.ReportAsync($"Чат недоступен, {reason}", "Текущий", reads + refreshes,
            reads * YouTubeQuotaCosts.ChatReadUnits + refreshes * YouTubeQuotaCosts.MonitoringPollUnits);
        Assert.That(reads, Is.EqualTo(20));
        Assert.That(refreshes, Is.EqualTo(1));
        Assert.That(ingestion.CaptureDiagnostics().EndedChatSignals, Is.EqualTo(reads));
        Assert.That(ingestion.CaptureDiagnostics().EndedChatRefreshes, Is.EqualTo(refreshes));
        Assert.That(ingestion.CaptureDiagnostics().State, Is.Not.EqualTo(ConnectionState.Connected));
        recovered = true;
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(received.Single().Message.Message, Is.EqualTo("live"));
    }

    [TestCase(-1)]
    [TestCase(3600)]
    public async Task Offline_timestamp_with_continuation_does_not_discard_the_last_messages(int offset)
    {
        var source = Substitute.For<IYouTubeActiveBroadcastSource>();
        source.CurrentBroadcast.Returns(_streamMonitor.CurrentBroadcast);
        var tokens = new List<string?>();
        var stoppedAt = _clock.UtcNow.AddSeconds(offset);
        var rest = new FakePollingClient((_, token) =>
        {
            tokens.Add(token);
            var message = TextItem($"id-{tokens.Count}", _clock.UtcNow, $"event-{tokens.Count}");
            return Task.FromResult(new YouTubeLiveChatBatch([message], tokens.Count == 1 ? "continue" : null,
                TimeSpan.FromSeconds(45), tokens.Count == 1 ? stoppedAt : _clock.UtcNow));
        });
        var received = new List<RawChatMessageReceived>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(received.Add);
        using var ingestion = CreateIngestion(new FakeStreamClient(_ =>
            throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2")), rest, source);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(45)));
        Assert.That(ingestion.CaptureDiagnostics().EndedChatSignals, Is.Zero);
        _clock.UtcNow += delay;
        var lastDelay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(tokens, Is.EqualTo(new string?[] { null, "continue" }));
        Assert.That(received.Select(e => e.Message.Message), Is.EqualTo(new[] { "event-1", "event-2" }));
        Assert.That(ingestion.CaptureDiagnostics().EndedChatSignals, Is.EqualTo(1));
        Assert.That(lastDelay, Is.EqualTo(TimeSpan.FromSeconds(45)));
        _clock.UtcNow += TimeSpan.FromSeconds(30);
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromSeconds(15)));
        Assert.That(tokens, Has.Count.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Ending_one_chat_does_not_delay_a_new_chat_or_a_persistent_chat_on_a_new_video(bool persistent)
    {
        var active = _streamMonitor.CurrentBroadcast!;
        var source = new MutableBroadcastSource { CurrentBroadcast = active };
        var calls = 0;
        var stream = new FakeStreamClient(_ =>
        {
            if (++calls == 1)
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.LiveChatEnded, "ended", "liveChatEnded");
            }
            return [new([], "cursor", TimeSpan.FromSeconds(5), null)];
        });
        using var ingestion = CreateIngestion(stream, new FakePollingClient((_, _) => throw new AssertionException("REST")), source);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        source.CurrentBroadcast = active with { Title = "Новое название" };
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(calls, Is.EqualTo(1));
        source.CurrentBroadcast = persistent ? active with { VideoId = "next" } : active with { LiveChatId = "next" };
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(ingestion.CaptureDiagnostics().State, Is.EqualTo(ConnectionState.Connected));
    }
}

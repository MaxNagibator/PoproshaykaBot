using NSubstitute;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Tests.Twitch.Helix;
using PoproshaykaBot.Core.Tests.YouTube.Chat;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Web;

namespace PoproshaykaBot.Core.Tests.YouTube.Quota;

[TestFixture, Category("YouTubeQuotaBench")]
public sealed class YouTubeQuotaBenchTests : YouTubeChatIngestionTestFixture
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(10);

    internal static Task ReportAsync(string scenario, string mode, int calls, int units,
        int? delivered = null, double? maxSeconds = null, string period = "10 мин") =>
        TestContext.Out.WriteLineAsync("quota-bench " + JsonSerializer.Serialize(new
        {
            scenario, mode, period, calls, units, delivered, maxSeconds,
        }));

    [Test]
    public async Task Drain_rest_backlog_after_silence()
    {
        const int count = 900;
        var start = _clock.UtcNow;
        var burst = start.AddSeconds(67);
        var baseline = await ReplayAsync(200);
        var current = await ReplayAsync(null);
        Assert.That(current.Calls, Is.LessThan(baseline.Calls));
        Assert.That(current.Delay, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(30)));

        async Task<(int Calls, TimeSpan Delay)> ReplayAsync(int? pageLimit)
        {
            _clock.UtcNow = start;
            var before = _quotaGovernor.CaptureDiagnostics().CommittedUnits;
            var received = new List<string>();
            using var subscription = _eventBus.Subscribe<RawChatMessageReceived>(message => received.Add(message.Message.Message));
            using var handler = new StubHttpMessageHandler();
            var offset = 0;
            handler.Responder = request =>
            {
                var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
                var requested = int.Parse(query["maxResults"]!);
                Assert.That(requested, Is.EqualTo(handler.Requests.Count == 1 ? 200 : 2000));
                Assert.That(query["pageToken"], Is.EqualTo(handler.Requests.Count == 1 ? null : $"offset-{offset}"));
                var available = _clock.UtcNow < burst ? 0 : count - offset;
                var length = Math.Min(available, Math.Min(requested, pageLimit ?? requested));
                var items = Enumerable.Range(offset, length).Select(i => new
                {
                    id = $"id-{i}",
                    snippet = new { type = "textMessageEvent", publishedAt = burst, textMessageDetails = new { messageText = $"event-{i}" } },
                    authorDetails = new { channelId = "UCviewer", displayName = "Viewer" },
                });
                offset += length;
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { nextPageToken = $"offset-{offset}", pollingIntervalMillis = 5000, items }),
                };
            };
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(YouTubeEndpoints.BotApiHttpClient).Returns(_ =>
                new HttpClient(handler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });
            using var ingestion = CreateIngestion(
                new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2")),
                new YouTubeRestLiveChatPollingClient(factory, _quotaGovernor));
            while (_clock.UtcNow < start + Duration)
            {
                var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
                if (received.Count >= count)
                {
                    break;
                }
                Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
                _clock.UtcNow += delay;
            }
            Assert.That(received, Is.EqualTo(Enumerable.Range(0, count).Select(i => $"event-{i}")));
            var units = _quotaGovernor.CaptureDiagnostics().CommittedUnits - before;
            var lag = _clock.UtcNow - burst;
            Assert.That(units, Is.EqualTo(handler.Requests.Count * YouTubeQuotaCosts.ChatReadUnits));
            await ReportAsync("REST, очередь из 900 сообщений", pageLimit.HasValue ? "200 за раз" : "Текущий",
                handler.Requests.Count, units, received.Count, lag.TotalSeconds, "До конца очереди");
            return (handler.Requests.Count, lag);
        }
    }

    [Test]
    public async Task Grpc_requires_a_cursor_and_a_whole_quiet_stream_before_slowing_down()
    {
        var calls = 0;
        var stream = new FakeStreamClient(_ =>
        {
            _clock.UtcNow += TimeSpan.FromSeconds(10);
            var empty = new YouTubeLiveChatBatch([], "next", Interval, null);
            return ++calls switch
            {
                3 => [empty with { NextPageToken = null }],
                6 => [empty, empty with { Items = [TextItem("wake", _clock.UtcNow, "message")] }, empty],
                8 => [empty with { PollingInterval = TimeSpan.FromSeconds(45) }],
                9 => [],
                _ => [empty, empty],
            };
        });
        using var ingestion = CreateIngestion(stream, new FakePollingClient((_, _) => throw new AssertionException("REST")));
        foreach (var seconds in new[] { 5, 10, 5, 5, 10, 5, 5, 45, 20 })
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(seconds)));
            Assert.That(ingestion.CaptureDiagnostics().PollingInterval, Is.EqualTo(delay));
            _clock.UtcNow += delay;
        }
        Assert.That(ingestion.CaptureDiagnostics().IdleGrpcDelays, Is.EqualTo(3));
    }

    [TestCase("grpc", "quiet")]
    [TestCase("grpc", "burst")]
    [TestCase("grpc", "active")]
    [TestCase("rest", "quiet")]
    [TestCase("rest", "burst")]
    [TestCase("rest", "active")]
    [TestCase("fallback", "burst")]
    public async Task Compare_read_schedules(string transport, string traffic)
    {
        var start = _clock.UtcNow;
        var source = transport switch { "grpc" => "gRPC", "rest" => "REST", _ => "gRPC и REST" };
        var baseline = await ReplayAsync(5);
        var intermediate = await ReplayAsync(15);
        if (transport == "fallback")
        {
            await ReplayAsync(5, onlyGrpc: true);
        }
        var current = await ReplayAsync(null);
        if (traffic == "active")
        {
            Assert.That(current, Is.EqualTo(baseline));
        }
        else
        {
            Assert.That(current.Calls, Is.LessThan(intermediate.Calls));
            Assert.That(intermediate.Calls, Is.LessThan(baseline.Calls));
        }

        if (traffic == "burst" && transport != "rest")
        {
            var oldCalls = await SweepAsync(5);
            var newCalls = await SweepAsync(null);
            Assert.That(newCalls, Is.LessThan(oldCalls));
        }

        async Task<int> SweepAsync(int? grpcCap)
        {
            var calls = 0;
            var worst = 0d;
            for (var shift = 0; shift < 30; shift++)
            {
                var result = await ReplayAsync(grpcCap, onlyGrpc: true, shift: shift);
                calls += result.Calls;
                worst = Math.Max(worst, result.MaxDelay);
            }
            await ReportAsync($"{source}, сумма за 30 сдвигов", grpcCap.HasValue ? "Прежний" : "Текущий",
                calls, calls * YouTubeQuotaCosts.ChatReadUnits, 30 * 80, worst, "30 × 10 мин");
            return calls;
        }

        async Task<(int Calls, double MaxDelay)> ReplayAsync(int? cap, bool onlyGrpc = false, int? shift = null)
        {
            int[] messages = traffic switch
            {
                "quiet" => [],
                "burst" => [.. Enumerable.Range(143 + (shift ?? 0), 40), .. Enumerable.Range(416 + (shift ?? 0), 40)],
                "active" => Enumerable.Range(0, 198).Select(i => i * 3 + 1).ToArray(),
                _ => throw new AssertionException($"Неизвестный сценарий чата {traffic}"),
            };
            _clock.UtcNow = start;
            var read = 0;
            var grpc = 0;
            var rest = 0;
            var sequence = 0;
            string? expectedToken = null;
            var delivered = new List<string>();
            var delays = new List<double>();
            using var subscription = _eventBus.Subscribe<RawChatMessageReceived>(item =>
            {
                delivered.Add(item.Message.Message);
                delays.Add((_clock.UtcNow - item.Timestamp).TotalSeconds);
            });
            using var ingestion = CreateIngestion(new Stream(Connect),
                new FakePollingClient((_, token) =>
                {
                    Assert.That(token, Is.EqualTo(expectedToken));
                    rest++;
                    return Task.FromResult(Batch());
                }), idleSchedule: cap.HasValue ? LimitIdleInterval : null);

            TimeSpan LimitIdleInterval(YouTubeChatTransportKind kind, TimeSpan interval) =>
                (!onlyGrpc || kind.IsOfficialStream()) && cap is { } seconds && interval.TotalSeconds > seconds
                    ? TimeSpan.FromSeconds(seconds)
                    : interval;

            var end = start + Duration;
            while (_clock.UtcNow < end)
            {
                var previousCalls = grpc + rest;
                var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
                Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
                if (previousCalls != grpc + rest)
                {
                    Assert.That(delay, Is.GreaterThanOrEqualTo(Interval));
                }
                _clock.UtcNow += delay;
            }

            Assert.That(delivered, Is.EqualTo(messages.Select(second => $"event-{second}")));
            if (cap is null)
            {
                var status = ingestion.CaptureDiagnostics();
                var extended = status.IdleGrpcDelays + status.IdleRestDelays;
                Assert.That(extended > 0, Is.EqualTo(traffic != "active"));
            }
            var max = delays.DefaultIfEmpty().Max();
            Assert.That(max, Is.LessThanOrEqualTo(30));
            var calls = grpc + rest;
            if (shift.HasValue)
            {
                return (calls, max);
            }
            var flow = traffic switch { "active" => "активный чат", "burst" => "два всплеска", _ => "тишина" };
            var mode = onlyGrpc ? "gRPC 5 с, REST до 30 с" : cap.HasValue ? $"До {cap} с" : "Текущий";
            await ReportAsync($"{source}, {flow}", mode, calls, calls * YouTubeQuotaCosts.ChatReadUnits,
                delivered.Count, delivered.Count == 0 ? null : max);
            return (calls, max);

            IEnumerable<YouTubeLiveChatBatch> Connect(string? token)
            {
                Assert.That(token, Is.EqualTo(expectedToken));
                if (transport == "rest" || (transport == "fallback" && grpc == 3))
                {
                    throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2");
                }
                grpc++;
                var close = _clock.UtcNow.AddSeconds(10);
                yield return Batch();
                while (read < messages.Length && start.AddSeconds(messages[read]) < close)
                {
                    _clock.UtcNow = start.AddSeconds(messages[read]);
                    yield return Batch();
                }
                _clock.UtcNow = close;
            }

            YouTubeLiveChatBatch Batch()
            {
                var items = new List<YouTubeLiveChatItem>();
                while (read < messages.Length && start.AddSeconds(messages[read]) <= _clock.UtcNow)
                {
                    var second = messages[read++];
                    items.Add(TextItem($"id-{second}", start.AddSeconds(second), $"event-{second}"));
                }
                expectedToken = $"cursor-{++sequence}";
                return new(items, expectedToken, Interval, null);
            }
        }
    }

    [TestCase("vote")]
    [TestCase("closed")]
    [TestCase("message")]
    [TestCase("new-poll")]
    public async Task Grpc_resets_idle_interval_on_poll_activity_even_if_the_last_batch_is_unchanged(string activity)
    {
        var start = _clock.UtcNow;
        var poll = TextItem("poll", start, "Дальше?") with
        {
            Kind = YouTubeLiveChatItemKind.Poll,
            Poll = new("Дальше?", [new("Да", 0)], false),
        };
        var change = activity switch
        {
            "vote" => poll with { Poll = new("Дальше?", [new("Да", 1)], false) },
            "closed" => poll with { Poll = poll.Poll with { IsClosed = true } },
            "message" => TextItem("viewer", start.AddSeconds(1), "Да"),
            _ => poll with { Id = "another" },
        };
        var delivered = new List<string>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(message => delivered.Add(message.Message.Message));
        var sequence = 0;
        var changed = false;
        using var ingestion = CreateIngestion(new Stream(Connect), Substitute.For<IYouTubeLiveChatPollingClient>());
        foreach (var seconds in new[] { 5, 5, 10, 20, 30 })
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay.TotalSeconds, Is.EqualTo(seconds));
            if (delay > Interval)
            {
                var previousSequence = sequence;
                _clock.UtcNow += Interval;
                delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
                Assert.That(sequence, Is.EqualTo(previousSequence));
                Assert.That(delay.TotalSeconds, Is.EqualTo(seconds - Interval.TotalSeconds));
            }
            _clock.UtcNow += delay;
        }
        Assert.That(delivered, Has.Count.EqualTo(1));
        changed = true;
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(Interval));
        Assert.That(delivered, Has.Count.EqualTo(activity == "vote" ? 1 : 2));
        Assert.That(ingestion.CaptureDiagnostics().IdleGrpcDelays, Is.EqualTo(3));

        IEnumerable<YouTubeLiveChatBatch> Connect(string? token)
        {
            Assert.That(token, Is.EqualTo(sequence == 0 ? null : $"cursor-{sequence}"));
            if (changed)
            {
                yield return new(activity == "message" ? [poll, change] : [change], $"cursor-{++sequence}", Interval, null);
            }
            _clock.UtcNow = _clock.UtcNow.AddSeconds(10);
            var currentPoll = changed && activity != "message" ? change : poll;
            yield return new(currentPoll.Poll?.IsClosed == true ? [] : [currentPoll], $"cursor-{++sequence}", Interval, null);
        }
    }

    private sealed class Stream(Func<string?, IEnumerable<YouTubeLiveChatBatch>> connect) : IYouTubeLiveChatStreamClient
    {
        public async IAsyncEnumerable<YouTubeLiveChatBatch> StreamBatchesAsync(string liveChatId, string? pageToken,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var batch in connect(pageToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return batch;
            }
        }
    }
}

using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Tests.Twitch.Helix;
using PoproshaykaBot.Core.Tests.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;

namespace PoproshaykaBot.Core.Tests.YouTube.Quota;

[TestFixture, Category("YouTubeQuotaBench")]
public sealed class YouTubeHttpStreamBenchTests : YouTubeChatIngestionTestFixture
{
    [TestCase("messages", 120, 40)]
    [TestCase("quiet", 22, 17)]
    [TestCase("poll", 23, 17)]
    [TestCase("voting", 120, 40)]
    public async Task Grpc_blocked_http_stream_vs_polling_on_the_same_events(string traffic, int polls, int streams)
    {
        var start = _clock.UtcNow;
        var hasPoll = traffic is "poll" or "voting";
        var expected = Enumerable.Range(0, traffic == "messages" ? 120 : 0).Select(i => $"event-{i}").ToList();
        await ReplayAsync(false, polls);
        await ReplayAsync(true, streams);

        async Task ReplayAsync(bool streaming, int requests)
        {
            _clock.UtcNow = start;
            var before = _quotaGovernor.CaptureDiagnostics().CommittedUnits;
            var received = new List<string>();
            using var sub = _eventBus.Subscribe<RawChatMessageReceived>(message => received.Add(message.Message.Message));
            using var handler = new StubHttpMessageHandler();
            var offset = 0;
            var calls = 0;
            handler.Responder = request =>
            {
                var uri = request.RequestUri!;
                Assert.That(uri.AbsolutePath, Is.EqualTo(streaming ? "/youtube/v3/liveChat/messages/stream" : "/youtube/v3/liveChat/messages"));
                var query = HttpUtility.ParseQueryString(uri.Query);
                Assert.That(query["pageToken"], Is.EqualTo(calls == 0 ? null : $"cursor+/{calls}="));
                calls++;
                if (streaming)
                {
                    Assert.That(uri.Host, Is.EqualTo("youtube.googleapis.com"));
                    _clock.UtcNow += TimeSpan.FromSeconds(10);
                }
                var available = Math.Min(expected.Count, (int)((_clock.UtcNow - start).TotalSeconds - 1) / 5 + 1);
                var items = Enumerable.Range(offset, available - offset).Select(i => new
                {
                    id = $"id-{i}",
                    snippet = new { type = "textMessageEvent", publishedAt = start.AddSeconds(1 + i * 5), textMessageDetails = new { messageText = expected[i] } },
                    authorDetails = new { channelId = "UCviewer", displayName = "Viewer" },
                });
                offset = available;
                var activePollItem = hasPoll ? new
                {
                    id = "poll",
                    snippet = new
                    {
                        type = "pollEvent",
                        publishedAt = start.AddSeconds(1),
                        pollDetails = new
                        {
                            metadata = new
                            {
                                questionText = "Дальше?",
                                options = new[] { new { optionText = "Да", tally = traffic == "voting" ? calls.ToString() : "0" } },
                            },
                        },
                    },
                    authorDetails = new { channelId = ChannelId, displayName = "Owner" },
                } : null;
                var batch = new { nextPageToken = $"cursor+/{calls}=", items, activePollItem };
                return new(HttpStatusCode.OK) { Content = streaming ? JsonContent.Create(new[] { batch }) : JsonContent.Create(batch) };
            };
            var factory = Factory(handler);
            var rest = new YouTubeRestLiveChatPollingClient(factory, _quotaGovernor);
            var blocked = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2"));
            using var ingestion = streaming
                ? CreateWithHttpFallback(blocked, new(factory, _quotaGovernor), rest)
                : CreateIngestion(blocked, rest);
            while (_clock.UtcNow < start.AddMinutes(10))
            {
                var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
                Assert.That(delay, Is.GreaterThan(TimeSpan.Zero));
                _clock.UtcNow += delay;
            }

            var units = _quotaGovernor.CaptureDiagnostics().CommittedUnits - before;
            var scenario = traffic switch
            {
                "messages" => "активный чат",
                "poll" => "опрос без изменений",
                "voting" => "новые голоса",
                _ => "тишина",
            };
            await YouTubeQuotaBenchTests.ReportAsync($"gRPC недоступен, {scenario}",
                streaming ? "HTTP streamList" : "REST list", calls, units, received.Count);
            if (hasPoll)
            {
                Assert.That(received, Has.Count.EqualTo(1));
                Assert.That(received[0], Does.Contain("Дальше?"));
            }
            else
            {
                Assert.That(received, Is.EqualTo(expected));
            }
            Assert.That(calls, Is.EqualTo(requests));
            Assert.That(units, Is.EqualTo(calls * YouTubeQuotaCosts.ChatReadUnits));
            var status = ingestion.CaptureDiagnostics();
            Assert.That(status.Transport, Is.EqualTo(streaming ? YouTubeChatTransport.HttpStream : YouTubeChatTransport.RestPolling));
            var idleDelays = traffic switch { "quiet" => streams - 1, "poll" => streams - 2, _ => 0 };
            Assert.That(status.IdleHttpStreamDelays, Is.EqualTo(streaming ? idleDelays : 0));
            Assert.That(status.TransportReasons!["gRPC.TransportUnsupported"], Is.EqualTo(1));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Partial_http_response_preserves_the_acknowledged_position_for_rest(bool brokenJson)
    {
        var pipe = new Pipe();
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) },
        };
        var http = new YouTubeHttpLiveChatStreamClient(Factory(handler), _quotaGovernor);
        var grpcTokens = new List<string?>();
        var grpc = new FakeStreamClient(token =>
        {
            grpcTokens.Add(token);
            return grpcTokens.Count switch
            {
                1 => [new([], "grpc", TimeSpan.FromSeconds(5), null)],
                2 => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2"),
                _ => [new([], "again", TimeSpan.FromSeconds(5), null)],
            };
        });
        var restTokens = new List<string?>();
        var rest = new FakePollingClient((_, token) =>
        {
            restTokens.Add(token);
            return Task.FromResult(new YouTubeLiveChatBatch(
                [TextItem("first", _clock.UtcNow, "first"), TextItem("second", _clock.UtcNow, "second")],
                "rest", TimeSpan.FromSeconds(5), null));
        });
        using var ingestion = CreateWithHttpFallback(grpc, http, rest);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new List<string>();
        using var sub = _eventBus.Subscribe<RawChatMessageReceived>(message =>
        {
            received.Add(message.Message.Message);
            first.TrySetResult();
        });
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reading = ingestion.RunSingleIterationAsync(cancellation.Token);
        await pipe.Writer.WriteAsync(" \n["u8.ToArray());
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("""
            {"nextPageToken":"confirmed","items":[{"id":"first","snippet":{"type":"textMessageEvent",
            "publishedAt":"2026-11-15T20:00:00Z","textMessageDetails":{"messageText":"first"}},
            "authorDetails":{"channelId":"UCviewer","displayName":"Viewer"}}]},
            """));
        await first.Task.WaitAsync(cancellation.Token);
        Assert.That(reading.IsCompleted, Is.False);
        Assert.That(HttpUtility.ParseQueryString(handler.Requests.Single().RequestUri!.Query)["pageToken"], Is.EqualTo("grpc"));
        var tail = brokenJson ? "{\"items\":[" : "{\"error\":{\"code\":503}}]";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(tail));
        await pipe.Writer.CompleteAsync();
        await reading;
        Assert.That(_quotaGovernor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(YouTubeQuotaCosts.ChatReadUnits));
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(restTokens, Is.EqualTo(new[] { "confirmed" }));
        Assert.That(received, Is.EqualTo(new[] { "first", "second" }));
        Assert.That(ingestion.CaptureDiagnostics().TransportReasons!["HttpStream.TransientError"], Is.EqualTo(1));
        _clock.UtcNow += TimeSpan.FromMinutes(10);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(grpcTokens, Is.EqualTo(new string?[] { null, "grpc", "rest" }));
        Assert.That(ingestion.CaptureDiagnostics().GapCount, Is.Zero);
    }

    [TestCase(401, "unauthorized", 1, false)]
    [TestCase(403, "forbidden", 5, false)]
    [TestCase(403, "quotaExceeded", 1, true)]
    [TestCase(429, "rateLimitExceeded", 5, false)]
    [TestCase(200, "quotaExceeded", 1, true)]
    public async Task Rejection_does_not_repeat_the_request_on_rest(int status, string reason, int expected, bool exhausted)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            error = new { code = status == 200 ? 403 : status, errors = new[] { new { reason } } },
        });
        using var handler = StubHttpMessageHandler.ReturnsJson((HttpStatusCode)status, status == 200 ? $"[{json}]" : json);
        var http = new YouTubeHttpLiveChatStreamClient(Factory(handler), _quotaGovernor);
        var composite = new CompositeYouTubeLiveChatReader(null,
            new(new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2"))),
            new(new FakePollingClient((_, _) => throw new AssertionException("REST")), _clock), _clock, httpStreamClient: http);
        using var ingestion = new YouTubeChatIngestionService(composite, new YouTubeChatMessageMapper(), _streamMonitor,
            _sessionContext, _authService, _accountsStore, _quotaGovernor, _eventBus, _clock,
            NullLogger<YouTubeChatIngestionService>.Instance);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(delay, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(5)));
        Assert.That(composite.SelectTransport(new(null, "chat")), Is.EqualTo(YouTubeChatTransportKind.OfficialHttpStream));
        var statusAfter = _quotaGovernor.CaptureDiagnostics();
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(statusAfter.ExhaustedByServer, Is.EqualTo(exhausted));
        Assert.That(statusAfter.ReservedUnits, Is.Zero);
        Assert.That(statusAfter.CommittedUnits, Is.EqualTo(expected));
        Assert.That(statusAfter.Methods!["liveChatMessages.streamList"].Calls, Is.EqualTo(1));
    }

    [TestCase(true, 429, false)]
    [TestCase(false, 429, true)]
    [TestCase(true, 503, true)]
    [TestCase(false, 503, false)]
    public async Task Retry_after_prevents_early_paid_retries_across_official_transports(bool streaming, int status, bool absolute)
    {
        var recovered = false;
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ =>
            {
                if (recovered)
                {
                    return new(HttpStatusCode.OK) { Content = new StringContent("{\"nextPageToken\":\"new\"}") };
                }
                var response = new HttpResponseMessage((HttpStatusCode)status);
                response.Headers.RetryAfter = absolute ? new(_clock.UtcNow.AddMinutes(2)) : new(TimeSpan.FromMinutes(2));
                return response;
            },
        };
        var factory = Factory(handler);
        var rest = new YouTubeRestLiveChatPollingClient(factory, _quotaGovernor);
        var blocked = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2"));
        using var ingestion = streaming
            ? CreateWithHttpFallback(blocked, new(factory, _quotaGovernor), rest)
            : CreateIngestion(blocked, rest);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        var end = _clock.UtcNow.AddMinutes(10);
        while (_clock.UtcNow < end)
        {
            var delay = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(delay, Is.EqualTo(TimeSpan.FromMinutes(2)));
            _clock.UtcNow += TimeSpan.FromSeconds(110);
            var remaining = await ingestion.RunSingleIterationAsync(CancellationToken.None);
            Assert.That(remaining, Is.EqualTo(TimeSpan.FromSeconds(10)));
            _clock.UtcNow += remaining;
        }

        var mode = streaming ? "HTTP streamList" : "REST list";
        await YouTubeQuotaBenchTests.ReportAsync($"Retry-After 120 с, HTTP {status}", mode, handler.Requests.Count,
            _quotaGovernor.CaptureDiagnostics().CommittedUnits);
        Assert.That(handler.Requests, Has.Count.EqualTo(5));
        Assert.That(handler.Requests.All(request => request.RequestUri!.AbsolutePath.EndsWith("/stream", StringComparison.Ordinal) == streaming), Is.True);
        var diagnostics = ingestion.CaptureDiagnostics();
        Assert.That(diagnostics.TransportReasons![streaming ? "HttpStream.RetryAfter" : "REST.RetryAfter"], Is.EqualTo(5));
        Assert.That(diagnostics.PollingInterval, Is.EqualTo(TimeSpan.FromMinutes(2)));
        recovered = true;
        // Через 10 минут заново проверяется доступность gRPC.
        _clock.UtcNow += await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(6));
        Assert.That(ingestion.CaptureDiagnostics().State, Is.EqualTo(ConnectionState.Connected));
    }

    [TestCase("chat")]
    [TestCase("session")]
    public async Task Retry_after_waits_for_the_same_context_only_and_outlasts_transport_cooldown(string change)
    {
        var source = new MutableBroadcastSource { CurrentBroadcast = _streamMonitor.CurrentBroadcast };
        var blocked = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2"));
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new(TimeSpan.FromHours(1)) },
            },
        };
        var rest = new YouTubeRestLiveChatPollingClient(Factory(handler), _quotaGovernor);
        using var ingestion = CreateIngestion(blocked, rest, source);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        _clock.UtcNow += TimeSpan.FromMinutes(59);
        source.CurrentBroadcast = source.CurrentBroadcast! with { Title = "Новое название" };
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        if (change == "chat")
        {
            source.CurrentBroadcast = source.CurrentBroadcast with { LiveChatId = "other" };
        }
        else
        {
            _sessionContext.Begin(_sessionContext.Current! with { BotChannelId = "UCother" });
        }
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Successful_rest_polling_interval_survives_an_early_wake_for_the_same_broadcast()
    {
        var blocked = new FakeStreamClient(_ => throw new YouTubeApiException(YouTubeApiErrorKind.TransportUnsupported, "HTTP/2"));
        using var handler = StubHttpMessageHandler.ReturnsJson(HttpStatusCode.OK, """{"nextPageToken":"continue","pollingIntervalMillis":45000}""");
        var rest = new YouTubeRestLiveChatPollingClient(Factory(handler), _quotaGovernor);
        using var ingestion = CreateIngestion(blocked, rest);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromSeconds(45)));
        _clock.UtcNow += TimeSpan.FromSeconds(10);
        Assert.That(await ingestion.RunSingleIterationAsync(CancellationToken.None), Is.EqualTo(TimeSpan.FromSeconds(35)));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        _clock.UtcNow += TimeSpan.FromSeconds(35);
        await ingestion.RunSingleIterationAsync(CancellationToken.None);
        Assert.That(handler.Requests, Has.Count.EqualTo(2));
        Assert.That(HttpUtility.ParseQueryString(handler.Requests[1].RequestUri!.Query)["pageToken"], Is.EqualTo("continue"));
    }

    [TestCase(429, YouTubeApiErrorKind.RateLimitExceeded, 5, true)]
    [TestCase(401, YouTubeApiErrorKind.Unauthorized, 1, true)]
    [TestCase(429, YouTubeApiErrorKind.RateLimitExceeded, 5, false)]
    [TestCase(401, YouTubeApiErrorKind.Unauthorized, 1, false)]
    public async Task Interrupted_error_body_does_not_hide_the_status_or_retry_on_rest(int status, YouTubeApiErrorKind kind, int units, bool streaming)
    {
        var pipe = new Pipe();
        await pipe.Writer.CompleteAsync(new IOException("Оборвано при получении ошибки"));
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => new((HttpStatusCode)status) { Content = new StreamContent(pipe.Reader.AsStream()) },
        };
        var factory = Factory(handler);
        var client = new YouTubeHttpLiveChatStreamClient(factory, _quotaGovernor);
        var rest = new YouTubeRestLiveChatPollingClient(factory, _quotaGovernor);
        await using var messages = client.StreamBatchesAsync("chat", null, CancellationToken.None).GetAsyncEnumerator();
        var error = streaming ? Assert.ThrowsAsync<YouTubeApiException>(async () => await messages.MoveNextAsync())
            : Assert.ThrowsAsync<YouTubeApiException>(async () => await rest.ListMessagesAsync("chat", null, CancellationToken.None));
        Assert.That(error!.Kind, Is.EqualTo(kind));
        Assert.That(_quotaGovernor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(units));
    }

    [Test]
    public async Task Local_exhaustion_and_missing_auth_do_not_charge_http_or_send_data()
    {
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => throw new YouTubeApiException(YouTubeApiErrorKind.Unauthorized, "До сети"),
        };
        var client = new YouTubeHttpLiveChatStreamClient(Factory(handler), _quotaGovernor);
        await using var missing = client.StreamBatchesAsync("chat", null, CancellationToken.None).GetAsyncEnumerator();
        var authError = Assert.ThrowsAsync<YouTubeApiException>(async () => await missing.MoveNextAsync());
        Assert.That(authError!.Kind, Is.EqualTo(YouTubeApiErrorKind.Unauthorized));
        _quotaGovernor.MarkExhaustedFromServer(PlatformAuthRole.Bot);
        await using var blocked = client.StreamBatchesAsync("chat", null, CancellationToken.None).GetAsyncEnumerator();
        var budgetError = Assert.ThrowsAsync<YouTubeApiException>(async () => await blocked.MoveNextAsync());
        Assert.That(budgetError!.Kind, Is.EqualTo(YouTubeApiErrorKind.LocalQuotaBudgetReached));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(_quotaGovernor.CaptureDiagnostics().CommittedUnits, Is.Zero);
        Assert.That(_quotaGovernor.CaptureDiagnostics().ReservedUnits, Is.Zero);
    }

    [TestCase(true, HttpStatusCode.OK, YouTubeApiErrorKind.None)]
    [TestCase(false, HttpStatusCode.OK, YouTubeApiErrorKind.Transient)]
    [TestCase(false, HttpStatusCode.TooManyRequests, YouTubeApiErrorKind.RateLimitExceeded)]
    public async Task Hanging_body_observes_cancellation_and_the_stream_deadline(bool cancelled, HttpStatusCode status, YouTubeApiErrorKind kind)
    {
        var pipe = new Pipe();
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ => new(status) { Content = new StreamContent(pipe.Reader.AsStream()) },
        };
        var time = new ManualTimeProvider(_clock.UtcNow);
        var client = new YouTubeHttpLiveChatStreamClient(Factory(handler), _quotaGovernor, timeProvider: time);
        using var cancellation = new CancellationTokenSource();
        await using var messages = client.StreamBatchesAsync("chat", null, cancellation.Token).GetAsyncEnumerator();
        var pending = messages.MoveNextAsync().AsTask();
        Assert.That(pending.IsCompleted, Is.False);
        if (cancelled)
        {
            await cancellation.CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        }
        else
        {
            time.Advance(TimeSpan.FromSeconds(30));
            var failure = Assert.ThrowsAsync<YouTubeApiException>(async () => await pending);
            Assert.That(failure!.Kind, Is.EqualTo(kind));
        }
        await pipe.Writer.CompleteAsync();
        Assert.That(_quotaGovernor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(YouTubeQuotaCosts.ChatReadUnits));
        Assert.That(_quotaGovernor.CaptureDiagnostics().ReservedUnits, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Json_objects_and_arrays_share_the_rest_mapper_and_one_lease(bool array)
    {
        const string first = """
            {"nextPageToken":"a","items":[{"id":"one","snippet":{"type":"messageDeletedEvent",
            "messageDeletedDetails":{"deletedMessageId":"old"}}}]}
            """;
        const string last = """
            {"nextPageToken":"b","items":[{"id":"two","snippet":{"type":"textMessageEvent",
            "textMessageDetails":{"messageText":"Привет"}}}]}
            """;
        using var handler = StubHttpMessageHandler.ReturnsJson(HttpStatusCode.OK, array ? $"[{first},{last}]" : $"{first}\n{last}");
        var client = new YouTubeHttpLiveChatStreamClient(Factory(handler), _quotaGovernor);
        var batches = new List<YouTubeLiveChatBatch>();
        await foreach (var batch in client.StreamBatchesAsync("chat&+", "page?+", CancellationToken.None))
        {
            batches.Add(batch);
        }
        var query = HttpUtility.ParseQueryString(handler.Requests.Single().RequestUri!.Query);
        Assert.That(query["part"], Is.EqualTo("id,snippet,authorDetails"));
        Assert.That(query["pageToken"], Is.EqualTo("page?+"));
        Assert.That(query["liveChatId"], Is.EqualTo("chat&+"));
        Assert.That(batches.Select(b => b.NextCursor?.Value), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(batches.All(b => b.NextCursor?.Transport == YouTubeChatTransportKind.OfficialHttpStream), Is.True);
        Assert.That(batches[0].Items.Single().Moderation!.TargetMessageId, Is.EqualTo("old"));
        Assert.That(batches[1].Items.Single().MessageText, Is.EqualTo("Привет"));
        Assert.That(batches[1].Items.Single().RawPayloadJson, Is.Null);
        Assert.That(_quotaGovernor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(YouTubeQuotaCosts.ChatReadUnits));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Monetary_events_and_temporary_ban_keep_the_cursor_and_do_not_trigger_a_paid_retry(bool streaming)
    {
        const string page = """
            {"nextPageToken":"continue","items":[
                {"id":"chat","snippet":{"type":"superChatEvent","superChatDetails":{"amountMicros":"1500000","currency":"USD"}}},
                {"id":"sticker","snippet":{"type":"superStickerEvent","superStickerDetails":{"amountMicros":"2500000"}}},
                {"id":"funding","snippet":{"type":"fanFundingEvent","fanFundingEventDetails":{"amountMicros":"3500000"}}},
                {"id":"ban","snippet":{"type":"userBannedEvent","userBannedDetails":{"banType":"temporary","banDurationSeconds":"30","bannedUserDetails":{"channelId":"viewer"}}}},
                {"id":"legacy","snippet":{"type":"superChatEvent","superChatDetails":{"amountMicros":4500000}}},
                {"id":"next","snippet":{"type":"textMessageEvent","textMessageDetails":{"messageText":"Дальше"}}}
            ]}
            """;
        using var handler = StubHttpMessageHandler.ReturnsJson(HttpStatusCode.OK, streaming ? $"[{page}]" : page);
        var factory = Factory(handler);
        YouTubeLiveChatBatch batch;
        if (streaming)
        {
            var client = new YouTubeHttpLiveChatStreamClient(factory, _quotaGovernor);
            await using var messages = client.StreamBatchesAsync("chat", null, CancellationToken.None).GetAsyncEnumerator();
            Assert.That(await messages.MoveNextAsync(), Is.True);
            batch = messages.Current;
            Assert.That(await messages.MoveNextAsync(), Is.False);
        }
        else
        {
            var client = new YouTubeRestLiveChatPollingClient(factory, _quotaGovernor);
            batch = await client.ListMessagesAsync("chat", null, CancellationToken.None);
        }
        Assert.That(batch.NextCursor?.Value, Is.EqualTo("continue"));
        Assert.That(batch.Items.Where(item => item.Monetary is not null).Select(item => item.Monetary!.AmountValue),
            Is.EqualTo(new[] { 1.5m, 2.5m, 3.5m, 4.5m }));
        Assert.That(batch.Items[3].Moderation!.BanDuration, Is.EqualTo(TimeSpan.FromSeconds(30)));
        Assert.That(batch.Items[^1].MessageText, Is.EqualTo("Дальше"));
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(_quotaGovernor.CaptureDiagnostics().CommittedUnits, Is.EqualTo(YouTubeQuotaCosts.ChatReadUnits));
    }

    private static IHttpClientFactory Factory(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(YouTubeEndpoints.BotApiHttpClient).Returns(_ =>
            new HttpClient(handler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });
        return factory;
    }

    private YouTubeChatIngestionService CreateWithHttpFallback(
        IYouTubeLiveChatStreamClient grpc, YouTubeHttpLiveChatStreamClient http, IYouTubeLiveChatPollingClient rest)
    {
        var composite = new CompositeYouTubeLiveChatReader(null, new(grpc), new(rest, _clock), _clock, httpStreamClient: http);
        return new(composite, new YouTubeChatMessageMapper(), _streamMonitor, _sessionContext, _authService,
            _accountsStore, _quotaGovernor, _eventBus, _clock, NullLogger<YouTubeChatIngestionService>.Instance);
    }
}

using Microsoft.Extensions.Logging;
using NSubstitute;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Tests.Chat;
using PoproshaykaBot.Core.Tests.Polls;
using PoproshaykaBot.Core.Tests.Twitch.Helix;
using PoproshaykaBot.Core.Tests.YouTube.Quota;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Collections.Concurrent;

namespace PoproshaykaBot.Core.Tests.YouTube.Chat;

[TestFixture]
public class YouTubeMessengerTests
{
    private string _directory = null!;
    private ManualTimeProvider _clock = null!;
    private YouTubeSettingsStore _settingsStore = null!;
    private YouTubeQuotaStore _quotaStore = null!;
    private YouTubeQuotaGovernor _quotaGovernor = null!;
    private YouTubeSentMessageTracker _sentTracker = null!;
    private CommandResponseTracker _responseTracker = null!;
    private IYouTubeActiveBroadcastSource _broadcastSource = null!;
    private ITargetChannelProvider _targetProvider = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"yt-messenger-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);

        _clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 16, 18, 0, 0, TimeSpan.Zero));
        _settingsStore = new YouTubeSettingsStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<YouTubeSettingsStore>.Instance, Path.Combine(_directory, "youtube.json"));
        _settingsStore.Save(new YouTubeSettings { Enabled = true, ProjectId = "proj-1", DailyQuotaBudget = 10_000 });

        _quotaStore = new YouTubeQuotaStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<YouTubeQuotaStore>.Instance, Path.Combine(_directory, "quota.json"));
        _quotaGovernor = new YouTubeQuotaGovernor(_quotaStore, _settingsStore, _clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<YouTubeQuotaGovernor>.Instance);

        _sentTracker = new YouTubeSentMessageTracker();
        _responseTracker = new CommandResponseTracker(_clock);

        _broadcastSource = Substitute.For<IYouTubeActiveBroadcastSource>();
        _broadcastSource.CurrentBroadcast.Returns(new YouTubeBroadcastSummary("vid-1", "UCbroadcaster", "Channel", "chat-1", "Live", _clock.GetUtcNow()));

        _targetProvider = Substitute.For<ITargetChannelProvider>();
        _targetProvider.Current.Returns(new TargetChannelState("UCbroadcaster", "UCbroadcaster", IsDebugSession: false, IsSendingAllowed: true));
    }

    [TearDown]
    public void TearDown()
    {
        _quotaStore.Dispose();

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public void Splitter_Preserves_Word_Boundaries_And_Does_Not_Split_Surrogate_Pairs()
    {
        var prefix = new string('a', 199);
        var withEmoji = prefix + "😀" + "tail";

        var chunks = YouTubeMessageSplitter.Split(withEmoji, 200);

        Assert.Multiple(() =>
        {
            Assert.That(chunks, Has.Count.EqualTo(2));
            Assert.That(chunks[0], Is.EqualTo(prefix));
            Assert.That(chunks[0].Length, Is.LessThanOrEqualTo(200));
            Assert.That(chunks[1], Is.EqualTo("😀tail"));
            Assert.That(char.IsHighSurrogate(chunks[0][^1]), Is.False);
            Assert.That(char.IsLowSurrogate(chunks[1][0]), Is.False);
        });
    }

    [Test]
    public async Task Manual_send_uses_selected_account_and_rejects_stale_stream_or_account()
    {
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "youtube-accounts.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "selected", "Selected", new()
        {
            ChannelId = "UCselected", AccessToken = "fixture-token", StoredScopes = [YouTubeScopes.ForceSsl],
        });
        var requested = new TaskCompletionSource<(string? ContextId, string? AccountId)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<YouTubeInsertMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new StubSendClient((_, _, _, ct) =>
        {
            requested.TrySetResult((PlatformAuthRequestOptions.CurrentContextId, PlatformAuthRequestOptions.ExpectedAccountId));
            return response.Task.WaitAsync(ct);
        });
        using var messenger = CreateMessenger(client, accounts);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        var sender = new ChatSenderAccount("UCselected", PlatformAuthRole.Bot, "selected");
        Assert.That(await messenger.SendAsAsync(sender, "old-video", "fixture"),
            Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.NotConnected)));
        Assert.That(await messenger.SendAsAsync(sender with { AccountId = "UCanother" }, "vid-1", "fixture"),
            Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.AuthorizationRequired)));

        var send = messenger.SendAsAsync(sender, "vid-1", "fixture");
        Assert.That(await requested.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(("selected", "UCselected")));
        Assert.That(send.IsCompleted, Is.False);
        response.SetResult(new YouTubeInsertMessageResult("sent-id", null));
        Assert.That(await send.WaitAsync(TimeSpan.FromSeconds(5)),
            Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1)));
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
    }

    [TestCase(null, ChatDeliveryStatus.Sent)]
    [TestCase(YouTubeApiErrorKind.LiveChatEnded, ChatDeliveryStatus.ChatUnavailable)]
    [TestCase(YouTubeApiErrorKind.Forbidden, ChatDeliveryStatus.Rejected)]
    [TestCase(YouTubeApiErrorKind.Transient, ChatDeliveryStatus.Unconfirmed)]
    public async Task Addressed_send_uses_the_bound_chat_when_another_channel_is_selected(
        YouTubeApiErrorKind? error, ChatDeliveryStatus expected)
    {
        var channel = new ChannelKey(StreamingPlatform.YouTube, "UCeducation");
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_directory, "channels.json"));
        catalog.Mutate(data => data.Channels.Add(new()
        {
            Platform = channel.Platform,
            ChannelId = channel.ChannelId,
            IsConfigured = true,
            BotAccountId = "UCbot",
            BotVerifiedSubjectId = "UCbot",
            BotContextId = "education-bot",
        }));
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "youtube-accounts.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "education-bot", "Education", new()
        {
            ChannelId = "UCbot",
            AccessToken = "fixture-token",
            StoredScopes = [YouTubeScopes.ForceSsl],
        });
        _broadcastSource.GetActiveBroadcast(channel).Returns(
            new YouTubeBroadcastSummary("video-a", channel.ChannelId, "Education", "chat-a", "Live", _clock.GetUtcNow()));
        _broadcastSource.CurrentBroadcast.Returns(
            new YouTubeBroadcastSummary("video-b", "UCgame", "Games", "chat-b", "Live", _clock.GetUtcNow()));
        var requests = new ConcurrentQueue<(string Chat, string? Context)>();
        var client = new StubSendClient((chat, _, _, _) =>
        {
            requests.Enqueue((chat, PlatformAuthRequestOptions.CurrentContextId));
            if (error is { } kind)
            {
                throw new YouTubeApiException(kind, "fixture");
            }

            return Task.FromResult(new YouTubeInsertMessageResult("sent-id", null));
        });
        var metrics = new ChatDeliveryMetrics();
        using var messenger = CreateMessenger(client, accounts, metrics, catalog);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        var unauthorized = messenger.SendTrackedTo(new(new ChannelKey(StreamingPlatform.YouTube, "UCunknown"), "unknown-chat"),
            "https://youtube.com/@games", ChatSendCategory.EventNotification, null);
        var stale = messenger.SendTrackedTo(new(channel, "previous-chat"), "https://youtube.com/@games",
            ChatSendCategory.EventNotification, null);
        var send = messenger.SendTrackedTo(new(channel, "chat-a"), "https://youtube.com/@games",
            ChatSendCategory.EventNotification, null);
        var delivery = await send.Delivery!.WaitAsync(TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unauthorized.EnqueueResult, Is.EqualTo(ChatEnqueueResult.AuthorizationRequired));
            Assert.That(stale.EnqueueResult, Is.EqualTo(ChatEnqueueResult.NotConnected));
            Assert.That(delivery.DeliveryStatus, Is.EqualTo(expected));
            Assert.That(requests, Is.EqualTo(new[] { ("chat-a", "education-bot") }));
            Assert.That(metrics.Capture([StreamingPlatform.YouTube]).Single(),
                Is.EqualTo(new ChatDeliveryCounts(StreamingPlatform.YouTube, 2, 1,
                    expected == ChatDeliveryStatus.Sent ? 1 : 0, expected == ChatDeliveryStatus.Sent ? 0 : 1)));
        }

        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
    }

    [TestCase(YouTubeApiErrorKind.Unauthorized, ChatDeliveryStatus.AuthorizationRequired)]
    [TestCase(YouTubeApiErrorKind.Forbidden, ChatDeliveryStatus.Rejected)]
    [TestCase(YouTubeApiErrorKind.Transient, ChatDeliveryStatus.Unconfirmed)]
    public async Task Manual_send_reports_actual_api_failure(YouTubeApiErrorKind apiError, ChatDeliveryStatus expected)
    {
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "youtube-accounts.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "selected", "Selected", new()
        {
            ChannelId = "UCselected", AccessToken = "fixture-token", StoredScopes = [YouTubeScopes.ForceSsl],
        });
        using var messenger = CreateMessenger(new StubSendClient((_, _, _, _) => throw new YouTubeApiException(apiError, "fixture")), accounts);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        var send = messenger.SendAsAsync(new("UCselected", PlatformAuthRole.Bot, "selected"), "vid-1", "fixture");
        await WaitAndAdvanceUntilAsync(() => send.IsCompleted);

        Assert.That(await send, Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.Queued, expected)));
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
    }

    [Test]
    public async Task Closing_queue_resolves_manual_sends_waiting_for_delivery()
    {
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "youtube-accounts.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "selected", "Selected", new()
        {
            ChannelId = "UCselected", AccessToken = "fixture-token", StoredScopes = [YouTubeScopes.ForceSsl],
        });
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<YouTubeInsertMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var messenger = CreateMessenger(new StubSendClient((_, _, _, ct) =>
        {
            requested.TrySetResult();
            return response.Task.WaitAsync(ct);
        }), accounts);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        var account = new ChatSenderAccount("UCselected", PlatformAuthRole.Bot, "selected");
        var first = messenger.SendAsAsync(account, "vid-1", "in flight");
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = messenger.SendAsAsync(account, "vid-1", "queued");
        messenger.Dispose();

        Assert.That(await first.WaitAsync(TimeSpan.FromSeconds(5)),
            Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Unconfirmed)));
        Assert.That(await second.WaitAsync(TimeSpan.FromSeconds(5)),
            Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.QueueClosed)));
    }

    [Test]
    public async Task MultiChunk_Send_Registers_All_Chunks_And_Drops_Tail_When_Second_Chunk_Hits_Quota()
    {
        var sentCalls = new ConcurrentQueue<(string Text, YouTubeQuotaPriority Priority)>();
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sendClient = new StubSendClient((chatId, text, priority, _) =>
        {
            sentCalls.Enqueue((text, priority));

            if (sentCalls.Count == 1)
            {
                firstSent.TrySetResult();
                return Task.FromResult(new YouTubeInsertMessageResult("yt-out-1", _clock.GetUtcNow()));
            }

            if (priority == YouTubeQuotaPriority.ScheduledBroadcast && sentCalls.Count == 2)
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.LocalQuotaBudgetReached, "лимит");
            }

            thirdSent.TrySetResult();
            return Task.FromResult(new YouTubeInsertMessageResult("yt-out-cmd", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(sendClient);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        var longBroadcast = new string('x', 190) + " " + new string('y', 190);
        var mark = new CommandResponseMark("стрим", CommandResponseTarget.Chat);

        var r1 = messenger.Send(longBroadcast, category: ChatSendCategory.ScheduledBroadcast);
        await firstSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var r2 = messenger.Send("Ответ команды", mark, ChatSendCategory.CommandReply);
        await WaitAndAdvanceUntilAsync(() => thirdSent.Task.IsCompleted);

        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(r1, Is.EqualTo(ChatEnqueueResult.Queued));
            Assert.That(r2, Is.EqualTo(ChatEnqueueResult.Queued));
            Assert.That(_sentTracker.Contains("yt-out-1", "chat-1"), Is.True);
            Assert.That(_sentTracker.Contains("yt-out-cmd", "chat-1"), Is.True);
            Assert.That(_sentTracker.Contains("yt-out-cmd", "chat-2"), Is.False);
            Assert.That(_responseTracker.TryConsume(StreamingPlatform.YouTube, "yt-out-cmd", new(StreamingPlatform.YouTube, "UCbroadcaster"), "chat-2"), Is.Null);
            Assert.That(_responseTracker.TryConsume(StreamingPlatform.YouTube, "yt-out-cmd", new(StreamingPlatform.YouTube, "UCbroadcaster"), "chat-1"), Is.EqualTo(mark));
            Assert.That(sentCalls.Count, Is.EqualTo(3));
        });
    }

    [Test]
    [Category("YouTubeQuotaBench")]
    public async Task Replayed_reply_is_sent_once_but_another_message_or_another_answer_is_not_suppressed()
    {
        var sent = new ConcurrentQueue<string>();
        using var messenger = CreateMessenger(new StubSendClient((_, text, _, _) =>
        {
            sent.Enqueue(text);
            return Task.FromResult(new YouTubeInsertMessageResult($"id-{sent.Count}", _clock.GetUtcNow()));
        }));
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        messenger.Reply("m-1", "Alice", "A");
        messenger.Reply("m-1", "Alice", "A");
        messenger.Reply("m-1", "Alice", "B");
        messenger.Reply("m-2", "Alice", "A");
        await WaitAndAdvanceUntilAsync(() => sent.Count >= 3);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.That(sent.ToArray(), Is.EqualTo(new[] { "@Alice A", "@Alice B", "@Alice A" }));
        Assert.That(_quotaGovernor.CaptureDiagnostics().DuplicateWrites, Is.EqualTo(1));
        await YouTubeQuotaBenchTests.ReportAsync("Четыре ответа, один повтор", "Текущий", sent.Count,
            sent.Count * YouTubeQuotaCosts.ChatSendUnits, sent.Count, period: "Эпизод");
    }

    [TestCase(12, 3, 2)]
    [TestCase(120, 1, 0)]
    [Category("YouTubeQuotaBench")]
    public async Task Rate_limited_outgoing_queue_respects_the_server_window_and_the_original_expiry(
        int seconds, int expectedCalls, int expectedSent)
    {
        DateTimeOffset? retryAt = null;
        using var handler = new StubHttpMessageHandler
        {
            Responder = _ =>
            {
                var now = _clock.GetUtcNow();
                retryAt ??= now.AddSeconds(seconds);
                return now < retryAt
                    ? new(System.Net.HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(retryAt.Value) } }
                    : new(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"sent\"}") };
            },
        };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(YouTubeEndpoints.BotApiHttpClient).Returns(_ =>
            new HttpClient(handler, disposeHandler: false) { BaseAddress = YouTubeEndpoints.RestApiBaseUri });
        var metrics = new ChatDeliveryMetrics();
        using var messenger = CreateMessenger(new YouTubeRestLiveChatSendClient(factory, _quotaGovernor), metrics: metrics);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        var first = messenger.SendTracked("first", ChatSendCategory.CommandReply).Delivery!;
        var second = messenger.SendTracked("second", ChatSendCategory.CommandReply).Delivery!;
        await WaitAndAdvanceUntilAsync(() => first.IsCompleted && second.IsCompleted);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
        var deliveries = await Task.WhenAll(first, second);
        var calls = handler.Requests.Count;
        var quota = _quotaGovernor.CaptureDiagnostics();
        await YouTubeQuotaBenchTests.ReportAsync($"Два ответа, Retry-After {seconds} с", "Текущий", calls, quota.CommittedUnits,
            deliveries.Sum(result => result.SentParts), period: "Эпизод");
        Assert.That(calls, Is.EqualTo(expectedCalls));
        Assert.That(quota.CommittedUnits, Is.EqualTo(expectedCalls * YouTubeQuotaCosts.ChatSendUnits));
        Assert.That(quota.SendRetryAfterResponses, Is.EqualTo(1));
        Assert.That(quota.SendsExpiringBeforeRetry, Is.EqualTo(2 - expectedSent));
        Assert.That(deliveries.Select(result => result.DeliveryStatus),
            Is.All.EqualTo(expectedSent > 0 ? ChatDeliveryStatus.Sent : ChatDeliveryStatus.Rejected));
        Assert.That(metrics.Capture([StreamingPlatform.YouTube]).Single(),
            Is.EqualTo(new ChatDeliveryCounts(StreamingPlatform.YouTube, 0, 2, expectedSent, 2 - expectedSent)));
        if (expectedSent > 0)
        {
            Assert.That(handler.RequestBodies[1], Does.Contain("first"));
            Assert.That(handler.RequestBodies[2], Does.Contain("second"));
        }
    }

    [TestCase(0, 2, 4)]
    [TestCase(3, 3, 4)]
    [Category("YouTubeQuotaBench")]
    public async Task Rate_limit_retries_stay_bounded_and_keep_the_longer_backoff(int header, int firstWait, int secondWait)
    {
        var attempts = new List<DateTimeOffset>();
        var client = new StubSendClient((_, _, _, _) =>
        {
            attempts.Add(_clock.GetUtcNow());
            throw new YouTubeApiException(YouTubeApiErrorKind.RateLimitExceeded, "429")
            {
                RetryAfter = header == 0 ? null : new(TimeSpan.FromSeconds(header)),
            };
        });
        using var messenger = CreateMessenger(client);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        var result = messenger.SendTracked("first", ChatSendCategory.CommandReply).Delivery!;
        await WaitAndAdvanceUntilAsync(() => result.IsCompleted);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.That((await result).DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Rejected));
        Assert.That(attempts, Has.Count.EqualTo(3));
        Assert.That(attempts[1] - attempts[0], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(firstWait)));
        Assert.That(attempts[2] - attempts[1], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(secondWait)));
        Assert.That(_quotaGovernor.CaptureDiagnostics().SendRetryAfterResponses, Is.EqualTo(header == 0 ? 0 : 3));
    }

    [Test]
    [Category("YouTubeQuotaBench")]
    public async Task Uncertain_post_is_not_replayed_but_subsequent_writes_respect_retry_after()
    {
        var attempts = new List<(string Text, DateTimeOffset At)>();
        var client = new StubSendClient((_, text, _, _) =>
        {
            attempts.Add((text, _clock.GetUtcNow()));
            if (attempts.Count == 1)
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.Transient, "503")
                {
                    RetryAfter = new(TimeSpan.FromSeconds(12)),
                };
            }
            return Task.FromResult(new YouTubeInsertMessageResult("sent", _clock.GetUtcNow()));
        });
        using var messenger = CreateMessenger(client);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        var first = messenger.SendTracked("first", ChatSendCategory.CommandReply).Delivery!;
        var second = messenger.SendTracked("second", ChatSendCategory.CommandReply).Delivery!;
        await WaitAndAdvanceUntilAsync(() => first.IsCompleted && second.IsCompleted);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.That((await first).DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Unconfirmed));
        Assert.That((await second).DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Sent));
        Assert.That(attempts.Select(a => a.Text), Is.EqualTo(new[] { "first", "second" }));
        Assert.That(attempts[1].At - attempts[0].At, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(12)));
        Assert.That(_quotaGovernor.CaptureDiagnostics().SendRetryAfterResponses, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("YouTubeQuotaBench")]
    public async Task Waiting_for_one_destination_does_not_hold_another_or_replay_the_first_part(bool changeChat)
    {
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "retry-accounts.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "selected", "Selected", new()
        {
            ChannelId = "UCselected", AccessToken = "fixture-token", StoredScopes = [YouTubeScopes.ForceSsl],
        });
        var attempts = new ConcurrentQueue<(string Text, DateTimeOffset At)>();
        var text = new string('x', 200) + "tail";
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new StubSendClient((_, chunk, _, _) =>
        {
            attempts.Enqueue((chunk, _clock.GetUtcNow()));
            if (attempts.Count == 2)
            {
                blocked.SetResult();
                throw new YouTubeApiException(YouTubeApiErrorKind.RateLimitExceeded, "429")
                {
                    RetryAfter = new(TimeSpan.FromSeconds(15)),
                };
            }
            return Task.FromResult(new YouTubeInsertMessageResult($"out-{attempts.Count}", _clock.GetUtcNow()));
        });
        using var messenger = CreateMessenger(client, accounts);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        var first = messenger.SendTracked(text, ChatSendCategory.CommandReply).Delivery!;
        await WaitAndAdvanceUntilAsync(() => blocked.Task.IsCompleted && messenger.QueueLength == 1);
        Task<ChatAccountSendResult> other;
        if (changeChat)
        {
            _broadcastSource.CurrentBroadcast.Returns(_broadcastSource.CurrentBroadcast! with { LiveChatId = "other-chat" });
            other = messenger.SendTracked("other", ChatSendCategory.CommandReply).Delivery!;
        }
        else
        {
            other = messenger.SendAsAsync(new("UCselected", PlatformAuthRole.Bot, "selected"), "vid-1", "other");
        }

        await WaitAndAdvanceUntilAsync(() => other.IsCompleted && first.IsCompleted);
        var firstResult = await first;
        Assert.That((await other).DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Sent));
        Assert.That(firstResult.DeliveryStatus, Is.EqualTo(changeChat ? ChatDeliveryStatus.ChatUnavailable : ChatDeliveryStatus.Sent));
        Assert.That(firstResult.SentParts, Is.EqualTo(changeChat ? 1 : 2));
        var actual = attempts.ToArray();
        Assert.That(actual.Select(a => a.Text), Is.EqualTo(changeChat
            ? new[] { new string('x', 200), "tail", "other" } : new[] { new string('x', 200), "tail", "other", "tail" }));
        Assert.That(actual[2].At - actual[1].At, Is.LessThan(TimeSpan.FromSeconds(15)));
        if (!changeChat)
        {
            Assert.That(actual[3].At - actual[1].At, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(15)));
        }
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("YouTubeQuotaBench")]
    public async Task Deferred_queue_remains_bounded_and_closes_all_tracked_sends_on_dispose(bool fillInFlight)
    {
        var attempts = 0;
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new StubSendClient(async (_, _, _, ct) =>
        {
            Interlocked.Increment(ref attempts);
            await response.Task.WaitAsync(ct);
            throw new YouTubeApiException(YouTubeApiErrorKind.RateLimitExceeded, "429")
            {
                RetryAfter = new(TimeSpan.FromSeconds(45)),
            };
        });
        using var messenger = CreateMessenger(client);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        var deliveries = new List<Task<ChatAccountSendResult>>
        {
            messenger.SendTracked("first", ChatSendCategory.CommandReply).Delivery!,
        };
        await WaitAndAdvanceUntilAsync(() => Volatile.Read(ref attempts) > 0);
        if (!fillInFlight)
        {
            response.SetResult();
            await WaitAndAdvanceUntilAsync(() => messenger.QueueLength == 1);
        }
        while (deliveries.Count < YouTubeMessenger.QueueCapacity)
        {
            deliveries.Add(messenger.SendTracked("next", ChatSendCategory.CommandReply).Delivery!);
        }
        Assert.That(messenger.Send("overflow"), Is.EqualTo(ChatEnqueueResult.QueueFull));
        if (fillInFlight)
        {
            response.SetResult();
            await WaitAndAdvanceUntilAsync(() => messenger.QueueLength == YouTubeMessenger.QueueCapacity);
        }
        messenger.Dispose();
        var results = await Task.WhenAll(deliveries);
        Assert.That(results.Select(result => result.DeliveryStatus), Is.All.EqualTo(ChatDeliveryStatus.QueueClosed));
        Assert.That(messenger.QueueLength, Is.Zero);
        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public async Task Reply_Avoids_Duplicate_Mention_And_Whisper_Falls_Back_To_Mention()
    {
        var texts = new ConcurrentQueue<string>();
        var allSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sendClient = new StubSendClient((_, text, _, _) =>
        {
            texts.Enqueue(text);

            if (texts.Count == 3)
            {
                allSent.TrySetResult();
            }

            return Task.FromResult(new YouTubeInsertMessageResult($"id-{texts.Count}", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(sendClient);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        messenger.Reply("m-1", "Alice", "Добро пожаловать, Alice!", category: ChatSendCategory.Greeting);
        await WaitAndAdvanceUntilAsync(() => !texts.IsEmpty);
        messenger.Reply("m-2", "Bob", "Рады видеть на стриме!", category: ChatSendCategory.Greeting);
        await WaitAndAdvanceUntilAsync(() => texts.Count >= 2);
        messenger.Whisper("u-3", "m-3", "Carol", "Твой ранг: Новичок", new CommandResponseMark("ранг", CommandResponseTarget.Whisper), ChatSendCategory.CommandReply);

        await WaitAndAdvanceUntilAsync(() => allSent.Task.IsCompleted);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);

        Assert.That(texts.ToArray(), Is.EqualTo(new[]
        {
            "Добро пожаловать, Alice!",
            "@Bob Рады видеть на стриме!",
            "@Carol Твой ранг: Новичок",
        }));
    }

    [Test]
    public async Task Transient_Does_Not_Retry_While_401_Retries_Once_And_Observer_Refuses_Synchronously()
    {
        var calls = 0;
        var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sendClient = new StubSendClient((_, text, _, _) =>
        {
            calls++;

            if (text == "uncertain")
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.Transient, "network timeout");
            }

            if (calls == 2)
            {
                throw new YouTubeApiException(YouTubeApiErrorKind.Unauthorized, "401");
            }

            secondCompleted.TrySetResult();
            return Task.FromResult(new YouTubeInsertMessageResult("id-after-401", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(sendClient);

        _targetProvider.Current.Returns(new TargetChannelState("UC", "UC", IsDebugSession: false, IsSendingAllowed: false));
        Assert.That(messenger.Send("blocked"), Is.EqualTo(ChatEnqueueResult.ObserverMode));

        _targetProvider.Current.Returns(new TargetChannelState("UC", "UC", IsDebugSession: false, IsSendingAllowed: true));
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        Assert.That(messenger.Send("uncertain", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));
        Assert.That(messenger.Send("retry401", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));

        await WaitAndAdvanceUntilAsync(() => secondCompleted.Task.IsCompleted);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(3));
            Assert.That(_sentTracker.Contains("id-after-401", "chat-1"), Is.True);
            Assert.That(messenger.SentCount, Is.EqualTo(1));
            Assert.That(messenger.FailedCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Expiration_PacificRollover_And_LiveChatChange_Drop_Stale_Items_Before_Send()
    {
        var calls = 0;
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendClient = new StubSendClient((_, _, _, _) =>
        {
            calls++;
            firstSent.TrySetResult();
            return Task.FromResult(new YouTubeInsertMessageResult($"msg-{calls}", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(sendClient);

        // 23:59:30 PST (07:59:30 UTC on Nov 16) -> 40s later crosses Pacific midnight (08:00:00 UTC)
        _clock.SetUtcNow(new DateTimeOffset(2026, 11, 16, 7, 59, 30, TimeSpan.Zero));
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        Assert.That(messenger.Send("first", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));
        await firstSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(messenger.Send("midnight-stale", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));

        // Advance past Pacific midnight before SendInterval finishes for the 2nd item
        _clock.Advance(TimeSpan.FromSeconds(45));
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.That(calls, Is.EqualTo(1), "Второй элемент должен быть отброшен при переходе через полночь PT");

        // Now test TTL expiration & liveChatId change
        calls = 0;
        _clock.SetUtcNow(new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero));

        var gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingClient = new StubSendClient(async (_, _, _, ct) =>
        {
            calls++;
            if (calls == 1)
            {
                gateStarted.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            return new YouTubeInsertMessageResult($"msg-{calls}", _clock.GetUtcNow());
        });

        using var messenger2 = CreateMessenger(blockingClient);
        await messenger2.StartAsync(new Progress<string>(), CancellationToken.None);

        messenger2.Send("blocker", category: ChatSendCategory.CommandReply);
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        messenger2.Send("ttl-expired", category: ChatSendCategory.CommandReply);
        messenger2.Send("chat-switched", category: ChatSendCategory.ScheduledBroadcast);

        // Advance > 90s and switch liveChatId before releasing blocker
        _clock.Advance(TimeSpan.FromSeconds(95));
        _broadcastSource.CurrentBroadcast.Returns(new YouTubeBroadcastSummary("vid-2", "UCbroadcaster", "Channel", "chat-2", "Live 2", _clock.GetUtcNow()));
        gate.TrySetResult();

        await messenger2.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.That(calls, Is.EqualTo(1), "Просроченные и относящиеся к старому liveChatId элементы не должны отправляться");
    }

    [TestCaseSource(typeof(ChatParityCases), nameof(ChatParityCases.Messages))]
    public async Task OutboundChat_ForwardsEachMessageToYouTube(string first, string second, string third)
    {
        var texts = new[] { first, second, third };
        var sent = new ConcurrentQueue<string>();
        using var messenger = CreateMessenger(new StubSendClient((_, text, _, _) =>
        {
            sent.Enqueue(text);
            return Task.FromResult(new YouTubeInsertMessageResult($"id-{sent.Count}", _clock.GetUtcNow()));
        }));
        var progress = new Progress<string>();
        await messenger.StartAsync(progress, CancellationToken.None);
        var deliveries = texts.Select(text => messenger.SendTracked(text, ChatSendCategory.ScheduledBroadcast).Delivery!).ToArray();
        await WaitAndAdvanceUntilAsync(() => deliveries.All(task => task.IsCompleted));
        await messenger.StopAsync(progress, CancellationToken.None);
        foreach (var delivery in deliveries)
        {
            Assert.That((await delivery).DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Sent));
        }

        Assert.That(sent, Is.EqualTo(texts));
    }

    [Test]
    public async Task TrackedBroadcast_ConfirmsOnlyAfterYouTubeAcceptsMessage()
    {
        var response = new TaskCompletionSource<YouTubeInsertMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new ChatDeliveryMetrics();
        using var messenger = CreateMessenger(new StubSendClient((_, _, _, _) => response.Task), metrics: metrics);
        var progress = new Progress<string>();
        await messenger.StartAsync(progress, CancellationToken.None);
        Assert.That(messenger.Send(string.Empty), Is.EqualTo(ChatEnqueueResult.EmptyMessage));
        var receipt = messenger.SendTracked("рассылка", ChatSendCategory.ScheduledBroadcast);

        Assert.That(receipt.EnqueueResult, Is.EqualTo(ChatEnqueueResult.Queued));
        Assert.That(receipt.Delivery!.IsCompleted, Is.False);
        Assert.That(metrics.Capture([StreamingPlatform.YouTube]).Single(),
            Is.EqualTo(new ChatDeliveryCounts(StreamingPlatform.YouTube, 1, 1, 0, 0)));
        response.SetResult(new("confirmed-id", _clock.GetUtcNow()));

        var delivery = await receipt.Delivery.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(delivery, Is.EqualTo(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1)));
        Assert.That(metrics.Capture([StreamingPlatform.YouTube]).Single(),
            Is.EqualTo(new ChatDeliveryCounts(StreamingPlatform.YouTube, 1, 1, 1, 0)));
        await messenger.StopAsync(progress, CancellationToken.None);
    }

    [Test]
    public async Task Send_Refuses_Response_From_Previous_Live_Chat_Even_Before_Queueing()
    {
        var sends = new List<string>();
        var client = new StubSendClient((chatId, _, _, _) =>
        {
            sends.Add(chatId);
            return Task.FromResult(new YouTubeInsertMessageResult("sent", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(client);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        var channel = new ChannelKey(StreamingPlatform.YouTube, "UCbroadcaster");
        var previous = new ChatOrigin(channel, "chat-1");
        _broadcastSource.CurrentBroadcast.Returns(new YouTubeBroadcastSummary("vid-2", channel.ChannelId, "Channel", "chat-2", "Live 2", _clock.GetUtcNow()));

        Assert.That(messenger.Send("old response", origin: previous), Is.EqualTo(ChatEnqueueResult.NotConnected));
        Assert.That(messenger.Send("new response", origin: new(channel, "chat-2")), Is.EqualTo(ChatEnqueueResult.Queued));
        await WaitAndAdvanceUntilAsync(() => sends.Count == 1);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);
        Assert.That(sends, Is.EqualTo(new[] { "chat-2" }));
    }

    [Test]
    public async Task Reply_Prepends_Mention_When_Name_Is_Only_Substring_Of_Word()
    {
        var sentTexts = new List<string>();
        var client = new StubSendClient((_, text, _, _) =>
        {
            sentTexts.Add(text);
            return Task.FromResult(new YouTubeInsertMessageResult($"msg-{sentTexts.Count}", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(client);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        messenger.Reply("msg-in-1", "Al", "Already done");
        await WaitAndAdvanceUntilAsync(() => sentTexts.Count == 1);

        messenger.Reply("msg-in-2", "Al", "Привет, Al!");
        await WaitAndAdvanceUntilAsync(() => sentTexts.Count == 2);

        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sentTexts[0], Is.EqualTo("@Al Already done"));
            Assert.That(sentTexts[1], Is.EqualTo("Привет, Al!"));
        });
    }

    [Test]
    public async Task Restart_After_StopAsync_And_Item_Exception_Do_Not_Strand_Queue()
    {
        var sentTexts = new List<string>();
        var attempts = 0;
        var client = new StubSendClient((_, text, _, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new InvalidOperationException("unexpected non-API error");
            }

            sentTexts.Add(text);
            return Task.FromResult(new YouTubeInsertMessageResult($"msg-{attempts}", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(client);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        Assert.That(messenger.Send("first", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));
        Assert.That(messenger.Send("second", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));
        await WaitAndAdvanceUntilAsync(() => sentTexts.Count == 1);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);

        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);
        Assert.That(messenger.Send("after-restart", category: ChatSendCategory.CommandReply), Is.EqualTo(ChatEnqueueResult.Queued));
        await WaitAndAdvanceUntilAsync(() => sentTexts.Count == 2);
        await messenger.StopAsync(new Progress<string>(), CancellationToken.None);

        Assert.That(sentTexts, Is.EqualTo(new[] { "second", "after-restart" }));
    }

    [Test]
    public async Task SendAsAsync_CancelledDuringRateLimitDelay_ReturnsQueueClosed()
    {
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "yt-delay-cancel.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "selected", "Alpha", new YouTubeAccountSettings
        {
            ChannelId = "UC-1",
            ChannelTitle = "Alpha",
            AccessToken = "token-1",
            RefreshToken = "refresh-1",
            StoredScopes = [YouTubeScopes.ForceSsl],
        });

        var sendAttempts = 0;
        var client = new StubSendClient((_, _, _, _) =>
        {
            sendAttempts++;
            return Task.FromResult(new YouTubeInsertMessageResult($"msg-{sendAttempts}", _clock.GetUtcNow()));
        });

        using var messenger = CreateMessenger(client, accounts);
        await messenger.StartAsync(new Progress<string>(), CancellationToken.None);

        var sender = new ChatSenderAccount("UC-1", PlatformAuthRole.Bot, "selected");
        var first = await messenger.SendAsAsync(sender, "vid-1", "first");
        Assert.That(first.DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Sent));

        var secondTask = messenger.SendAsAsync(sender, "vid-1", "second");
        await Task.Delay(50);

        messenger.Dispose();

        var second = await secondTask;

        Assert.Multiple(() =>
        {
            Assert.That(sendAttempts, Is.EqualTo(1));
            Assert.That(second.DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.QueueClosed));
            Assert.That(second.SentParts, Is.Zero);
        });
    }

    [Test]
    public async Task AuthHandlers_CheckExpectedAccountId_AndReportUnauthorizedOnMismatch()
    {
        var accounts = new YouTubeAccountsStore(filePath: Path.Combine(_directory, "yt-handler-match.json"));
        accounts.UpsertContext(PlatformAuthRole.Bot, "selected", "Other", new YouTubeAccountSettings
        {
            ChannelId = "UC-OTHER", ChannelTitle = "Other", AccessToken = "bot-token", RefreshToken = "bot-refresh",
        });
        accounts.UpsertContext(PlatformAuthRole.Broadcaster, "bc-ctx", "Owner", new YouTubeAccountSettings
        {
            ChannelId = "UC-OWNER", ChannelTitle = "Owner", AccessToken = "bc-token", RefreshToken = "bc-refresh",
        });

        var auth = new StubPlatformAuthService(
            (PlatformAuthRole.Bot, "selected", "bot-token"),
            (PlatformAuthRole.Broadcaster, "bc-ctx", "bc-token"));

        using var botHandler = new BotYouTubeAuthHandler(
            auth, Microsoft.Extensions.Logging.Abstractions.NullLogger<BotYouTubeAuthHandler>.Instance, accounts)
        {
            InnerHandler = new OkHttpMessageHandler(),
        };
        using var broadcasterHandler = new BroadcasterYouTubeAuthHandler(
            auth, Microsoft.Extensions.Logging.Abstractions.NullLogger<BroadcasterYouTubeAuthHandler>.Instance, accounts)
        {
            InnerHandler = new OkHttpMessageHandler(),
        };
        using var botClient = new HttpClient(botHandler);
        using var broadcasterClient = new HttpClient(broadcasterHandler);

        YouTubeApiException? mismatch;
        using (PlatformAuthRequestOptions.UseContext("selected", "UC-EXPECTED"))
        {
            mismatch = Assert.ThrowsAsync<YouTubeApiException>(
                async () => await botClient.GetAsync("https://www.googleapis.com/youtube/v3/liveChat/messages"));
        }

        HttpResponseMessage broadcasterResponse;
        using (PlatformAuthRequestOptions.UseContext("bc-ctx", "UC-OWNER"))
        {
            broadcasterResponse = await broadcasterClient.GetAsync("https://www.googleapis.com/youtube/v3/liveChat/messages");
        }

        Assert.Multiple(() =>
        {
            Assert.That(mismatch, Is.Not.Null);
            Assert.That(mismatch!.Kind, Is.EqualTo(YouTubeApiErrorKind.Unauthorized));
            Assert.That(broadcasterResponse.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
        });
    }

    private sealed class StubPlatformAuthService(params (PlatformAuthRole Role, string ContextId, string Token)[] tokens)
        : IPlatformAuthService
    {
        public StreamingPlatform Platform => StreamingPlatform.YouTube;

        public ValueTask<string?> GetAccessTokenAsync(PlatformAuthRole role, bool forceRefresh = false, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>(null);

        public ValueTask<string?> GetAccessTokenAsync(
            PlatformAuthRole role, string? contextId, bool forceRefresh = false, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>(tokens.FirstOrDefault(t => t.Role == role && t.ContextId == contextId).Token);

        public bool HasUsableAccessToken(PlatformAuthRole role) => true;

        public bool TryClearAccessToken(PlatformAuthRole role, string failedAccessToken) => false;

        public void ResetRetryState(PlatformAuthRole role)
        {
        }
    }

    private sealed class OkHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    private async Task WaitAndAdvanceUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (!condition() && DateTime.UtcNow < deadline)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(10);
        }

        Assert.That(condition(), Is.True, "Ожидание завершения отправки с продвижением ManualTimeProvider истекло");
    }

    private YouTubeMessenger CreateMessenger(
        IYouTubeLiveChatSendClient sendClient, YouTubeAccountsStore? accountsStore = null,
        ChatDeliveryMetrics? metrics = null, ChannelCatalogStore? catalog = null)
    {
        return new YouTubeMessenger(
            sendClient,
            _broadcastSource,
            _targetProvider,
            _quotaGovernor,
            _sentTracker,
            _responseTracker,
            _clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<YouTubeMessenger>.Instance,
            accountsStore: accountsStore,
            deliveryMetrics: metrics,
            channelCatalog: catalog);
    }

    private sealed class StubSendClient(
        Func<string, string, YouTubeQuotaPriority, CancellationToken, Task<YouTubeInsertMessageResult>> handler)
        : IYouTubeLiveChatSendClient
    {
        public Task<YouTubeInsertMessageResult> InsertMessageAsync(
            string liveChatId,
            string messageText,
            YouTubeQuotaPriority priority,
            CancellationToken cancellationToken)
        {
            return handler(liveChatId, messageText, priority, cancellationToken);
        }
    }
}

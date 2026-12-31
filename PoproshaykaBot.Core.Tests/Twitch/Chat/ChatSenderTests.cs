using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Tests.Chat;
using PoproshaykaBot.Core.Tests.Debugging;
using PoproshaykaBot.Core.Tests.Polls;
using PoproshaykaBot.Core.Tests.Server;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Twitch.Helix;
using System.Net;

namespace PoproshaykaBot.Core.Tests.Twitch.Chat;

[TestFixture]
public class ChatSenderTests
{
    private static readonly ChannelKey TestChannel = new(StreamingPlatform.Twitch, "1");

    [SetUp]
    public void SetUp()
    {
        _helix = Substitute.For<ITwitchHelixClient>();
        _broadcasterIdProvider = Substitute.For<IBroadcasterIdProvider>();
        _botUserIdProvider = Substitute.For<IBotUserIdProvider>();

        _broadcasterIdProvider.GetAsync(Arg.Any<CancellationToken>()).Returns("1");
        _botUserIdProvider.GetAsync(Arg.Any<CancellationToken>()).Returns("2");

        _targetChannel = new();
        _time = new()
        {
            UtcNow = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero),
        };

        _tracker = new(_time);

        _logger = new();
        _deliveryMetrics = new();
        _sender = new(_helix, _broadcasterIdProvider, _botUserIdProvider, _targetChannel, _tracker, _logger,
            deliveryMetrics: _deliveryMetrics);
    }

    private ITwitchHelixClient _helix = null!;
    private IBroadcasterIdProvider _broadcasterIdProvider = null!;
    private IBotUserIdProvider _botUserIdProvider = null!;
    private FakeTargetChannelProvider _targetChannel = null!;
    private TestTimeProvider _time = null!;
    private CommandResponseTracker _tracker = null!;
    private RecordingLogger<ChatSender> _logger = null!;
    private ChatSender _sender = null!;
    private ChatDeliveryMetrics _deliveryMetrics = null!;

    [TestCase(true, ChatDeliveryStatus.Sent)]
    [TestCase(false, ChatDeliveryStatus.AuthorizationRequired)]
    public async Task TrackedSend_UsesExplicitChannelAndRecordsDelivery(bool keepAuthorization, ChatDeliveryStatus expected)
    {
        var directory = Directory.CreateTempSubdirectory("twitch-addressed-send");
        try
        {
            var channels = new PlatformChannelRegistry();
            channels.SetBinding(new(TestChannel, "selected-channel", "default", "default", 1));
            var explicitChannel = new ChannelKey(StreamingPlatform.Twitch, "3");
            var catalog = new ChannelCatalogStore(filePath: Path.Combine(directory.FullName, "channels.json"));
            catalog.Mutate(data => data.Channels.Add(new()
            {
                Platform = explicitChannel.Platform,
                ChannelId = explicitChannel.ChannelId,
                IsConfigured = true,
                BotAccountId = "4",
                BotVerifiedSubjectId = "4",
                BotContextId = "other-bot",
            }));
            var accounts = new AccountsStore(filePath: Path.Combine(directory.FullName, "accounts.json"));
            accounts.UpsertContext(PlatformAuthRole.Bot, "other-bot", "Bot", new()
            {
                UserId = "4",
                RefreshToken = "fixture-token",
                StoredScopes = [.. TwitchScopes.BotRequired],
            });
            var authorization = new TwitchChannelAuthorization(accounts, catalog, channels, _targetChannel);
            var sender = new ChatSender(_helix, _broadcasterIdProvider, _botUserIdProvider, _targetChannel, _tracker, _logger,
                channelRegistry: channels, authorization: authorization, deliveryMetrics: _deliveryMetrics);
            _helix.SendChatMessageAsync("3", "4", "invitation", null, Arg.Any<CancellationToken>()).Returns("sent-id");

            var skipped = sender.EnqueueTracked("invitation", origin: new(new(StreamingPlatform.Twitch, "5"), "5"));
            var receipt = sender.EnqueueTracked("invitation", origin: new(explicitChannel, "3"));
            if (!keepAuthorization)
            {
                catalog.Mutate(data => data.Channels.Clear());
            }

            var progress = new Progress<string>();
            await sender.StartAsync(progress, CancellationToken.None);
            await sender.StopAsync(progress, CancellationToken.None);

            Assert.That(skipped.EnqueueResult, Is.EqualTo(ChatEnqueueResult.NotConnected));
            Assert.That(receipt.EnqueueResult, Is.EqualTo(ChatEnqueueResult.Queued));
            var delivery = await receipt.Delivery!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(delivery.DeliveryStatus, Is.EqualTo(expected));
            Assert.That(_deliveryMetrics.Capture([StreamingPlatform.Twitch]).Single(),
                Is.EqualTo(new ChatDeliveryCounts(StreamingPlatform.Twitch, 1, 1,
                    keepAuthorization ? 1 : 0, keepAuthorization ? 0 : 1)));
            await _helix.Received(keepAuthorization ? 1 : 0)
                .SendChatMessageAsync("3", "4", "invitation", null, Arg.Any<CancellationToken>());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Addressed_Response_Uses_Original_Broadcaster_And_Rejects_Closed_Connection()
    {
        var origin = new ChatOrigin(TestChannel, TestChannel.ChannelId);
        _broadcasterIdProvider.GetAsync(Arg.Any<CancellationToken>()).Returns("new-broadcaster");
        _helix.SendChatMessageAsync(Arg.Any<string>(), "2", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns("outgoing-id");

        var progress = new Progress<string>();
        await _sender.StartAsync(progress, CancellationToken.None);
        Assert.That(_sender.Enqueue("reply", "incoming-id", null, origin), Is.EqualTo(ChatEnqueueResult.Queued));
        await _sender.StopAsync(progress, CancellationToken.None);

        await _helix.Received(1).SendChatMessageAsync(TestChannel.ChannelId, "2", "reply", "incoming-id", Arg.Any<CancellationToken>());
        origin.Close();
        Assert.That(_sender.Enqueue("late", "incoming-id", null, origin), Is.EqualTo(ChatEnqueueResult.NotConnected));
    }

    [TestCaseSource(typeof(ChatParityCases), nameof(ChatParityCases.Messages))]
    public async Task OutboundChat_ForwardsEachMessageToTwitch(string first, string second, string third)
    {
        var texts = new[] { first, second, third };
        var sent = new List<string>();
        _helix.SendChatMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent.Add(call.ArgAt<string>(2));
                return Task.FromResult<string?>($"id-{sent.Count}");
            });
        var progress = new Progress<string>();
        var receipts = texts.Select(text => _sender.EnqueueTracked(text)).ToArray();
        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);
        foreach (var receipt in receipts)
        {
            Assert.That((await receipt.Delivery!).DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.Sent));
        }

        Assert.That(sent, Is.EqualTo(texts));
    }

    [Test]
    public async Task EnqueueAsync_AfterRestart_DeliversMessage()
    {
        var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        _helix.SendChatMessageAsync(Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent.TrySetResult(call.ArgAt<string>(2));
                return Task.FromResult<string?>("msg-1");
            });

        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueAsync("hello", null, null, CancellationToken.None);

        var delivered = await sent.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await _sender.StopAsync(progress, CancellationToken.None);

        Assert.That(delivered, Is.EqualTo("hello"));
    }

    [TestCase(ChatDeliveryStatus.Sent)]
    [TestCase(ChatDeliveryStatus.ChatUnavailable)]
    [TestCase(ChatDeliveryStatus.ObserverMode)]
    public async Task TrackedSend_RechecksChannelAndObserverModeAfterEnqueue(ChatDeliveryStatus expected)
    {
        _helix.SendChatMessageAsync("1", "2", "рассылка", null, Arg.Any<CancellationToken>()).Returns("sent-id");
        Assert.That(_sender.Enqueue(string.Empty, null, null), Is.EqualTo(ChatEnqueueResult.EmptyMessage));
        var receipt = _sender.EnqueueTracked("рассылка");
        Assert.That(receipt.EnqueueResult, Is.EqualTo(ChatEnqueueResult.Queued));
        Assert.That(receipt.Delivery!.IsCompleted, Is.False);
        if (expected == ChatDeliveryStatus.ChatUnavailable)
        {
            _targetChannel.Login = "new-channel";
        }
        if (expected == ChatDeliveryStatus.ObserverMode)
        {
            _targetChannel.IsSendingAllowed = false;
        }

        var progress = new Progress<string>();
        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        var delivery = await receipt.Delivery.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(delivery.DeliveryStatus, Is.EqualTo(expected));
            Assert.That(delivery.SentParts, Is.EqualTo(expected == ChatDeliveryStatus.Sent ? 1 : 0));
            Assert.That(_deliveryMetrics.Capture([StreamingPlatform.Twitch]).Single(),
                Is.EqualTo(new ChatDeliveryCounts(StreamingPlatform.Twitch, 1, 1,
                    expected == ChatDeliveryStatus.Sent ? 1 : 0, expected == ChatDeliveryStatus.Sent ? 0 : 1)));
        });
        await _helix.Received(expected == ChatDeliveryStatus.Sent ? 1 : 0)
            .SendChatMessageAsync("1", "2", "рассылка", null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TrackedSend_StoppingDuringRateLimitWaitClosesTheQueue()
    {
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _helix.SendChatMessageAsync("1", "2", "рассылка", null, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            rejected.TrySetResult();
            return Task.FromException<string?>(
                new HelixRequestException(HttpMethod.Post, "/chat/messages", HttpStatusCode.TooManyRequests, null, null));
        });

        var progress = new Progress<string>();
        await _sender.StartAsync(progress, CancellationToken.None);
        var receipt = _sender.EnqueueTracked("рассылка");
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _sender.StopAsync(progress, new CancellationToken(canceled: true));

        var delivery = await receipt.Delivery!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(delivery.DeliveryStatus, Is.EqualTo(ChatDeliveryStatus.QueueClosed));
    }

    [Test]
    public async Task EnqueueAsync_InObserverMode_DoesNotReachTwitch()
    {
        _targetChannel.IsDebugSession = true;
        _targetChannel.IsSendingAllowed = false;

        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueAsync("hello", null, null, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        await _helix.DidNotReceiveWithAnyArgs().SendChatMessageAsync(default!, default!, default!, default, default);
    }

    [Test]
    public async Task EnqueueAsync_SentMessage_IsLoggedWithChannelAndText()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _helix.SendChatMessageAsync(Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                sent.TrySetResult();
                return Task.FromResult<string?>("msg-1");
            });

        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueAsync("привет чат", null, null, CancellationToken.None);

        await sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await _sender.StopAsync(progress, CancellationToken.None);

        var line = _logger.Entries
            .Where(entry => entry.Level == LogLevel.Information)
            .Select(entry => entry.Message)
            .FirstOrDefault(message => message.Contains("привет чат", StringComparison.Ordinal));

        Assert.That(line, Is.Not.Null, "Успешная отправка должна попадать в лог");
        Assert.That(line, Does.Contain("test-channel"));
    }

    [Test]
    public async Task Ответ_команды_кладёт_id_каждого_чанка_в_набор_ожидаемого_эха()
    {
        var sentIds = new List<string>();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _helix.SendChatMessageAsync(Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var id = $"msg-{sentIds.Count + 1}";
                sentIds.Add(id);

                if (sentIds.Count == 2)
                {
                    delivered.TrySetResult();
                }

                return Task.FromResult<string?>(id);
            });

        var mark = new CommandResponseMark("помощь", CommandResponseTarget.Chat);
        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueAsync(new string('a', 700), null, mark, CancellationToken.None);

        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _sender.StopAsync(progress, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(_tracker.TryConsume(StreamingPlatform.Twitch, "msg-1", TestChannel), Is.EqualTo(mark), "Первый чанк должен попасть в набор");
            Assert.That(_tracker.TryConsume(StreamingPlatform.Twitch, "msg-2", TestChannel), Is.EqualTo(mark), "Второй чанк должен попасть в набор");
        });
    }

    [Test]
    public async Task Отклонённое_твичем_сообщение_в_набор_ожидаемого_эха_не_попадает()
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _helix.SendChatMessageAsync(Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(_ =>
            {
                attempted.TrySetResult();
                throw new HelixMessageDroppedException("duplicate", "дубликат");
            });

        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueAsync("дубль", null, new("помощь", CommandResponseTarget.Chat), CancellationToken.None);

        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _sender.StopAsync(progress, CancellationToken.None);

        Assert.That(_tracker.TryConsume(StreamingPlatform.Twitch, "msg-1", TestChannel), Is.Null);
    }

    [Test]
    public async Task Шёпот_уходит_лично_каждым_чанком_и_в_чат_не_пишет()
    {
        var whispered = new List<string>();

        _helix.SendWhisperAsync("2", "u1", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                whispered.Add(call.ArgAt<string>(2));
                return Task.CompletedTask;
            });

        var mark = new CommandResponseMark("помощь", CommandSettings.WhisperToCaller);
        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueWhisperAsync(new string('a', 700), "u1", "incoming-1", mark, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(whispered.Select(x => x.Length), Is.EqualTo(new[] { 500, 200 }),
                "Шёпот режется по 500 символов – больше Twitch не принимает от незнакомого получателя");

            Assert.That(_sender.SentCount, Is.EqualTo(2));
        });

        await _helix.DidNotReceiveWithAnyArgs().SendChatMessageAsync(default!, default!, default!, default, default);
    }

    [TestCase(HttpStatusCode.Unauthorized, "Missing scope: user:manage:whispers")]
    [TestCase(HttpStatusCode.Unauthorized, "The user in the from_user_id query parameter must have a verified phone number")]
    [TestCase(HttpStatusCode.Forbidden, "Suspended users may not send whispers")]
    [TestCase(HttpStatusCode.BadRequest, "The recipient's settings prevent this sender from whispering them")]
    [TestCase(HttpStatusCode.TooManyRequests, "Too many whisper recipients")]
    public async Task Отказ_шёпота_уводит_весь_ответ_в_реплай_с_одной_строкой_журнала(HttpStatusCode status, string reason)
    {
        _helix.SendWhisperAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new HelixRequestException(HttpMethod.Post, "/helix/whispers", status, reason, null));

        var replies = new List<string?>();

        _helix.SendChatMessageAsync("1", "2", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                replies.Add(call.ArgAt<string?>(3));
                return Task.FromResult<string?>($"msg-{replies.Count}");
            });

        var mark = new CommandResponseMark("помощь", CommandSettings.WhisperToCaller);
        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueWhisperAsync(new string('a', 700), "u1", "incoming-1", mark, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        var refusals = _logger.Entries.Count(entry => entry.Level == LogLevel.Warning
                                                      && entry.Message.Contains("шёпот", StringComparison.Ordinal));

        Assert.Multiple(() =>
        {
            Assert.That(replies, Is.EqualTo(new[] { "incoming-1", "incoming-1" }), "Оба чанка уходят реплаем на сообщение вызвавшего");
            Assert.That(refusals, Is.EqualTo(1), "Отказ пишется одной строкой, второй чанк шёпот уже не пробует");
            Assert.That(_tracker.TryConsume(StreamingPlatform.Twitch, "msg-1", TestChannel), Is.EqualTo(mark), "Эхо отката опознаётся как ответ команды");
            Assert.That(_tracker.TryConsume(StreamingPlatform.Twitch, "msg-2", TestChannel), Is.EqualTo(mark));
        });

        await _helix.Received(1).SendWhisperAsync("2", "u1", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Шёпот_самому_боту_не_запрашивается_и_уходит_реплаем()
    {
        _helix.SendChatMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("msg-1"));

        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueWhisperAsync("ответ", "2", "incoming-1", null, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        await _helix.DidNotReceiveWithAnyArgs().SendWhisperAsync(default!, default!, default!, default);
        await _helix.Received(1).SendChatMessageAsync("1", "2", "ответ", "incoming-1", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Шёпот_в_режиме_наблюдателя_не_уходит_никуда()
    {
        _targetChannel.IsDebugSession = true;
        _targetChannel.IsSendingAllowed = false;

        var progress = new Progress<string>();

        await _sender.StartAsync(progress, CancellationToken.None);
        await _sender.EnqueueWhisperAsync("ответ", "u1", "incoming-1", null, CancellationToken.None);
        await _sender.StopAsync(progress, CancellationToken.None);

        await _helix.DidNotReceiveWithAnyArgs().SendWhisperAsync(default!, default!, default!, default);
        await _helix.DidNotReceiveWithAnyArgs().SendChatMessageAsync(default!, default!, default!, default, default);
    }

    [TestCase("пустое", 0, ChatEnqueueResult.EmptyMessage)]
    [TestCase("наблюдатель", 0, ChatEnqueueResult.ObserverMode)]
    [TestCase("закрыта", 0, ChatEnqueueResult.QueueClosed)]
    [TestCase("переполнена", 1000, ChatEnqueueResult.QueueFull)]
    [TestCase("часть кусков", 999, ChatEnqueueResult.Queued)]
    public async Task Enqueue_возвращает_исход_постановки(string scenario, int prefilled, ChatEnqueueResult expected)
    {
        for (var i = 0; i < prefilled; i++)
        {
            _sender.Enqueue("x", null, null);
        }

        var message = new string('a', 600);

        switch (scenario)
        {
            case "пустое":
                message = "   ";
                break;
            case "наблюдатель":
                _targetChannel.IsSendingAllowed = false;
                break;
            case "закрыта":
                await _sender.StopAsync(new Progress<string>(), CancellationToken.None);
                break;
        }

        Assert.That(_sender.Enqueue(message, null, null), Is.EqualTo(expected));
    }
}

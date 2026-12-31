using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Twitch.Chat;

namespace PoproshaykaBot.Core.Chat.Handlers;

public sealed class FarewellMessageHandler : IEventHandler<PlatformConnectionChanged>, IEventSubscriber, IDisposable
{
    private readonly IChatPlatformRegistry _platformRegistry;
    private readonly AudienceTracker _audienceTracker;
    private readonly IBroadcastMessenger _messenger;
    private readonly SettingsManager _settingsManager;
    private readonly ILogger<FarewellMessageHandler> _logger;
    private readonly IDisposable _subscription;
    private readonly IEventBus _eventBus;
    private readonly AutomaticMessageDispatcher? _automaticMessages;

    public FarewellMessageHandler(
        IChatPlatformRegistry platformRegistry,
        AudienceTracker audienceTracker,
        IBroadcastMessenger messenger,
        SettingsManager settingsManager,
        IEventBus eventBus,
        ILogger<FarewellMessageHandler> logger,
        AutomaticMessageDispatcher? automaticMessages = null)
    {
        _platformRegistry = platformRegistry;
        _audienceTracker = audienceTracker;
        _messenger = messenger;
        _settingsManager = settingsManager;
        _logger = logger;
        _eventBus = eventBus;
        _automaticMessages = automaticMessages;
        _subscription = eventBus.Subscribe(this);
    }

    public Task HandleAsync(PlatformConnectionChanged @event, CancellationToken cancellationToken)
    {
        if (@event.Phase != BotLifecyclePhase.Disconnecting)
        {
            return Task.CompletedTask;
        }

        if (!_platformRegistry.TryGet(@event.Platform, out var platform) || !platform.IsConnected)
        {
            _logger.LogDebug("Прощальное сообщение для {Platform} пропущено: бот не заходил в канал в этой сессии", @event.Platform);
            return Task.CompletedTask;
        }

        var audience = _audienceTracker.ForPlatform(platform.Id);
        if (_automaticMessages is { } dispatcher)
        {
            DispatchRules(dispatcher, @event, audience, cancellationToken);
            return Task.CompletedTask;
        }

        var messageSettings = _settingsManager.Current.Twitch.Messages;

        if (!messageSettings.FarewellEnabled)
        {
            _logger.LogInformation("Коллективное прощание выключено настройкой Messages.FarewellEnabled");
        }

        var activeUsers = audience.ActiveUserCount;
        var messages = new List<string>();

        if (messageSettings.FarewellEnabled)
        {
            if (activeUsers == 0)
            {
                _logger.LogInformation(
                    "Коллективное прощание для {Platform} пропущено: AudienceTracker пуст – ни одного нефильтрованного сообщения за сессию",
                    platform.Id);
            }
            else
            {
                var collectiveFarewell = audience.CreateCollectiveFarewell();

                if (!string.IsNullOrWhiteSpace(collectiveFarewell))
                {
                    messages.Add(collectiveFarewell);
                    _logger.LogInformation(
                        "Сформировано коллективное прощание для {Platform} для {Count} зрителей",
                        platform.Id,
                        activeUsers);
                }
            }
        }

        var image = messages.Count > 0 ? messageSettings.MarkFor(BotMessageKeys.Farewell) : null;
        if (messageSettings.DisconnectionEnabled
            && !string.IsNullOrWhiteSpace(messageSettings.Disconnection))
        {
            messages.Add(messageSettings.Disconnection);
            image = messageSettings.MarkFor(BotMessageKeys.Disconnect) ?? image;
        }

        SendFarewell(platform.Id, messages, image);
        return Task.CompletedTask;
    }

    private void SendFarewell(StreamingPlatform platform, List<string> messages, CommandResponseMark? image)
    {
        if (messages.Count == 0)
        {
            _logger.LogDebug("На фазе Disconnecting не сформировано ни одного прощального сообщения для {Platform}", platform);
            return;
        }

        var text = string.Join(" ", messages);

        try
        {
            var result = _messenger.Send(platform, text, ChatSendCategory.Greeting, image);

            if (result is ChatEnqueueResult.Queued)
            {
                _logger.LogInformation(
                    "Прощальное сообщение для {Platform} поставлено в очередь ({Length} симв.)",
                    platform,
                    text.Length);
            }
            else
            {
                _logger.LogDebug(
                    "Прощальное сообщение для {Platform} не поставлено в очередь ChatSender: {Reason}",
                    platform,
                    ChatEnqueueResults.DescribeRefusal(result));
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось поставить прощальное сообщение для {Platform} в очередь", platform);
        }
    }

    public void Dispose()
    {
        _subscription.Dispose();
    }

    private void DispatchRules(AutomaticMessageDispatcher dispatcher, PlatformConnectionChanged change,
        PlatformAudienceTracker audience, CancellationToken cancellationToken)
    {
        var channel = dispatcher.GetSelectedChannel(change.Platform);
        var fact = new AutomaticMessageFact(AutomaticMessageTrigger.BotDisconnecting, new(change.OccurredAtUtc),
            dispatcher.GetActiveProfile(), channel, SourceStreamId: channel is { } source ? dispatcher.GetStreamId(source) : null);
        var messages = new List<string>();
        CommandResponseMark? image = null;
        bool Compose(AutomaticMessageRule rule, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.IsNullOrWhiteSpace(rule.ImageId);
            messages.Add(text);
            image = CommandResponseMark.ForImage(rule.Trigger == AutomaticMessageTrigger.ViewerFarewell
                ? BotMessageKeys.Farewell : BotMessageKeys.Disconnect, rule.ImageId) ?? image;
            return true;
        }

        var names = audience.GetActiveDisplayNames();
        if (names.Count > 0)
        {
            var list = string.Join(", ", names);
            var farewell = dispatcher.DispatchAsync(fact with
            {
                Trigger = AutomaticMessageTrigger.ViewerFarewell,
                TemplateValues = new Dictionary<string, string>(StringComparer.Ordinal) { ["username"] = list, ["usernames"] = list },
            }, Compose, cancellationToken);
            _eventBus.ContinueAfterPublish(() => farewell);
        }

        var disconnect = dispatcher.DispatchAsync(fact, Compose, cancellationToken);
        SendFarewell(change.Platform, messages, image);
        _eventBus.ContinueAfterPublish(() => disconnect);
    }
}

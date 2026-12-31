using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;

namespace PoproshaykaBot.Core.Chat.Handlers;

public sealed class AutomaticMessageLifecycle : IEventHandler<BotJoinedChannel>, IEventSubscriber, IDisposable
{
    private readonly AutomaticMessageDispatcher _dispatcher;
    private readonly IEventBus _events;
    private readonly IDisposable[] _subscriptions;

    public AutomaticMessageLifecycle(AutomaticMessageDispatcher dispatcher, IEventBus events)
    {
        _dispatcher = dispatcher;
        _events = events;
        _subscriptions =
        [
            events.Subscribe<BotJoinedChannel>(this),
            events.Subscribe<PlatformChatAvailabilityChanged>(availability =>
            {
                if (availability.IsAvailable)
                {
                    events.ContinueAfterPublish(() => dispatcher.RetryWaitingAsync(availability.Platform));
                }
            }),
            events.Subscribe<YouTubeActiveBroadcastChanged>(changed =>
                events.ContinueAfterPublish(() => dispatcher.RetryWaitingAsync(changed.Platform))),
            events.Subscribe<StreamWentOffline>((offline, _) =>
                dispatcher.FinishWaitingAsync(offline.Platform, offline.ChannelId, new(offline.OccurredAtUtc))),
        ];
    }

    public Task HandleAsync(BotJoinedChannel joined, CancellationToken cancellationToken)
    {
        if (_dispatcher.GetSelectedChannel(joined.Platform) is { } channel)
        {
            var fact = new AutomaticMessageFact(AutomaticMessageTrigger.BotConnected, new(joined.OccurredAtUtc),
                _dispatcher.GetActiveProfile(), channel, SourceStreamId: _dispatcher.GetStreamId(channel));
            var dispatch = _dispatcher.DispatchAsync(fact, cancellationToken);
            _events.ContinueAfterPublish(() => dispatch);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }
}

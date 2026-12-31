using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Infrastructure.Events.Polling;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;

namespace PoproshaykaBot.Core.Polls.Handlers;

public sealed class PollChatAnnouncementHandler :
    IEventHandler<PollStarted>,
    IEventHandler<PollProgressed>,
    IEventHandler<PollFinalized>,
    IEventHandler<PollTerminated>,
    IEventHandler<PollArchived>,
    IEventSubscriber,
    IDisposable
{
    private readonly IBroadcastMessenger _messenger;
    private readonly PollsStore _pollsStore;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, DateTime> _lastProgressAnnouncement = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly List<IDisposable> _subscriptions;
    private readonly AutomaticMessageDispatcher? _automaticMessages;

    public PollChatAnnouncementHandler(
        IBroadcastMessenger messenger,
        PollsStore pollsStore,
        IEventBus eventBus,
        TimeProvider timeProvider,
        AutomaticMessageDispatcher? automaticMessages = null)
    {
        _messenger = messenger;
        _pollsStore = pollsStore;
        _timeProvider = timeProvider;
        _automaticMessages = automaticMessages;
        _subscriptions =
        [
            eventBus.Subscribe<PollStarted>(this),
            eventBus.Subscribe<PollProgressed>(this),
            eventBus.Subscribe<PollFinalized>(this),
            eventBus.Subscribe<PollTerminated>(this),
            eventBus.Subscribe<PollArchived>(this),
        ];
    }

    private PollChatTemplatesSettings Templates => _pollsStore.Load().ChatTemplates;

    public Task HandleAsync(PollStarted @event, CancellationToken cancellationToken)
    {
        if (_automaticMessages is { } automatic)
        {
            return PublishFactAsync(automatic, AutomaticMessageTrigger.PollStarted, @event.Snapshot, null, false, cancellationToken);
        }

        var templates = Templates;

        if (!templates.StartEnabled)
        {
            return Task.CompletedTask;
        }

        var message = Render(templates.StartTemplate, @event.Snapshot, null, false);
        SendIfNotEmpty(message, templates.MarkFor(BotMessageKeys.PollStart));
        return Task.CompletedTask;
    }

    public Task HandleAsync(PollProgressed @event, CancellationToken cancellationToken)
    {
        if (_automaticMessages is { } automatic)
        {
            return PublishFactAsync(automatic, AutomaticMessageTrigger.PollProgress, @event.Snapshot, null, false, cancellationToken);
        }

        var templates = Templates;

        if (!templates.ProgressEnabled)
        {
            return Task.CompletedTask;
        }

        if (!ShouldAnnounceProgress(@event.Snapshot.PollId, templates.ProgressAnnounceIntervalSeconds))
        {
            return Task.CompletedTask;
        }

        var message = Render(templates.ProgressTemplate, @event.Snapshot, null, false);
        SendIfNotEmpty(message, templates.MarkFor(BotMessageKeys.PollProgress));
        return Task.CompletedTask;
    }

    public Task HandleAsync(PollFinalized @event, CancellationToken cancellationToken)
    {
        if (_automaticMessages is { } automatic)
        {
            return PublishFactAsync(automatic, AutomaticMessageTrigger.PollEnded, @event.Snapshot, @event.Winner, @event.WinnerIsTie, cancellationToken);
        }

        var templates = Templates;

        if (!templates.EndEnabled)
        {
            return Task.CompletedTask;
        }

        var message = Render(templates.EndTemplate, @event.Snapshot, @event.Winner, @event.WinnerIsTie);
        SendIfNotEmpty(message, templates.MarkFor(BotMessageKeys.PollEnd));
        return Task.CompletedTask;
    }

    public Task HandleAsync(PollTerminated @event, CancellationToken cancellationToken)
    {
        if (_automaticMessages is { } automatic)
        {
            return PublishFactAsync(automatic, AutomaticMessageTrigger.PollTerminated, @event.Snapshot, null, false, cancellationToken);
        }

        var templates = Templates;

        if (!templates.TerminatedEnabled)
        {
            return Task.CompletedTask;
        }

        var message = Render(templates.TerminatedTemplate, @event.Snapshot, null, false);
        SendIfNotEmpty(message, templates.MarkFor(BotMessageKeys.PollTerminated));
        return Task.CompletedTask;
    }

    public Task HandleAsync(PollArchived @event, CancellationToken cancellationToken)
    {
        if (_automaticMessages is { } automatic)
        {
            return PublishFactAsync(automatic, AutomaticMessageTrigger.PollArchived, @event.Snapshot, null, false, cancellationToken);
        }

        var templates = Templates;

        if (!templates.ArchivedEnabled)
        {
            return Task.CompletedTask;
        }

        var message = Render(templates.ArchivedTemplate, @event.Snapshot, null, false);
        SendIfNotEmpty(message, templates.MarkFor(BotMessageKeys.PollArchived));
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
    }

    private static string FormatChoices(IReadOnlyList<PollChoiceSnapshot> choices)
    {
        return string.Join(" | ", choices.Select((c, i) => $"{i + 1}) {c.Title}"));
    }

    private static string FormatStatus(PollSnapshotStatus status)
    {
        return status switch
        {
            PollSnapshotStatus.Active => "активно",
            PollSnapshotStatus.Completed => "завершено",
            PollSnapshotStatus.Terminated => "завершено досрочно",
            PollSnapshotStatus.Archived => "архивировано",
            PollSnapshotStatus.Moderated => "заблокировано модерацией",
            PollSnapshotStatus.Invalid => "отклонено",
            _ => status.ToString(),
        };
    }

    private bool ShouldAnnounceProgress(string pollId, int intervalSeconds)
    {
        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            if (_lastProgressAnnouncement.TryGetValue(pollId, out var lastUtc)
                && (now - lastUtc).TotalSeconds < intervalSeconds)
            {
                return false;
            }

            _lastProgressAnnouncement[pollId] = now;
            return true;
        }
    }

    private void SendIfNotEmpty(string message, CommandResponseMark? mark)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            _messenger.Send(StreamingPlatform.Twitch, message, ChatSendCategory.EventNotification, mark);
        }
    }

    private Task PublishFactAsync(AutomaticMessageDispatcher dispatcher, AutomaticMessageTrigger trigger,
        PollSnapshot snapshot, PollChoiceSnapshot? winner, bool winnerIsTie, CancellationToken cancellationToken)
    {
        var fact = new AutomaticMessageFact(trigger, _timeProvider.GetUtcNow(), dispatcher.GetActiveProfile(),
            dispatcher.GetSelectedChannel(StreamingPlatform.Twitch),
            TemplateValues: GetValues(snapshot, winner, winnerIsTie), SubjectId: snapshot.PollId);
        return dispatcher.DispatchAsync(fact, cancellationToken);
    }

    private string Render(string template, PollSnapshot snapshot, PollChoiceSnapshot? winner, bool winnerIsTie) =>
        MessageTemplate.For(template).WithValues(GetValues(snapshot, winner, winnerIsTie)).Render();

    private IReadOnlyDictionary<string, string> GetValues(PollSnapshot snapshot, PollChoiceSnapshot? winner, bool winnerIsTie)
    {
        var leader = snapshot.Leader;
        var winnerTitle = winnerIsTie ? "ничья" : winner?.Title ?? string.Empty;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["title"] = snapshot.Title,
            ["choices"] = FormatChoices(snapshot.Choices),
            ["leader"] = leader?.Title ?? string.Empty,
            ["leaderVotes"] = (leader?.Votes ?? 0).ToString(),
            ["totalVotes"] = snapshot.TotalVotes.ToString(),
            ["durationLeft"] = FormatDurationLeft(snapshot),
            ["winner"] = winnerTitle,
            ["winnerVotes"] = (winner?.Votes ?? 0).ToString(),
            ["status"] = FormatStatus(snapshot.Status),
        };
    }

    private string FormatDurationLeft(PollSnapshot snapshot)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var remaining = snapshot.EndsAtUtc - now;

        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        var totalMinutes = (int)Math.Round(remaining.TotalMinutes);

        return totalMinutes switch
        {
            0 => $"{(int)remaining.TotalSeconds} сек",
            1 => "1 мин",
            _ => $"{totalMinutes} мин",
        };
    }
}

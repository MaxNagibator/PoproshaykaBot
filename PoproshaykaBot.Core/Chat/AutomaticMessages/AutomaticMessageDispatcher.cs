using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Collections.Concurrent;

namespace PoproshaykaBot.Core.Chat.AutomaticMessages;

public sealed class AutomaticMessageDispatcher(
    AutomaticMessageStore store,
    IChatPlatformRegistry platforms,
    PlatformChannelRegistry bindings,
    ChannelCatalogStore catalog,
    IBroadcastPlatformTargetsProvider profileTargets,
    BroadcastProfilesStore profiles,
    IEventBus events,
    SseService overlay,
    TimeProvider clock,
    ILogger<AutomaticMessageDispatcher> logger,
    IYouTubeActiveBroadcastSource? youtube = null)
{
    private readonly ConcurrentDictionary<Guid, PendingSend> _waiting = new();
    private readonly ConcurrentDictionary<(Guid Rule, string Subject), DateTimeOffset> _lastProgress = new();

    public Guid? GetActiveProfile()
    {
        var saved = profiles.Load();
        return saved.LastAppliedProfileId is { } id && saved.Profiles.Exists(profile => profile.Id == id) ? id : null;
    }

    public async Task DispatchAsync(AutomaticMessageFact fact, CancellationToken cancellationToken)
    {
        await DispatchAsync(fact, null, cancellationToken).ConfigureAwait(false);
    }

    internal async Task DispatchAsync(
        AutomaticMessageFact fact, Func<AutomaticMessageRule, string, bool>? composeLegacySourceReply,
        CancellationToken cancellationToken)
    {
        await DispatchAsync(fact, composeLegacySourceReply, null, cancellationToken).ConfigureAwait(false);
    }

    internal Task DispatchTimerAsync(AutomaticMessageFact fact, TimerDispatch timer) =>
        DispatchAsync(fact, null, timer, CancellationToken.None);

    private async Task DispatchAsync(
        AutomaticMessageFact fact, Func<AutomaticMessageRule, string, bool>? composeLegacySourceReply,
        TimerDispatch? timer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (fact.SubjectId is { } subject && fact.Trigger is AutomaticMessageTrigger.PollEnded
            or AutomaticMessageTrigger.PollTerminated or AutomaticMessageTrigger.PollArchived)
        {
            foreach (var key in _lastProgress.Keys.Where(key => string.Equals(key.Subject, subject, StringComparison.Ordinal)))
            {
                _lastProgress.TryRemove(key, out _);
            }
        }

        var saved = store.Load().Rules;
        var rules = AutomaticMessageSelector.Select(saved, fact);
        if (fact.Trigger == AutomaticMessageTrigger.ObsOutputStopped)
        {
            var matches = rules.ToArray();
            if (matches.Length == 0)
            {
                var configured = saved.Any(rule => AutomaticMessageSelector.MatchesTrigger(rule, fact));
                logger.LogDebug("Выход OBS «{Output}» остановлен. Автосообщение пропущено. {Reason}",
                    fact.ObsOutputName, configured ? "Не выполнены условия правила" : "Нет включённого правила для этого выхода");
                return;
            }

            rules = matches;
        }
        var deliveries = rules.SelectMany(rule => DispatchRule(rule, fact, composeLegacySourceReply, timer)).ToArray();
        await Task.WhenAll(deliveries).ConfigureAwait(false);
    }

    private IEnumerable<Task> DispatchRule(
        AutomaticMessageRule rule, AutomaticMessageFact fact,
        Func<AutomaticMessageRule, string, bool>? composeLegacySourceReply, TimerDispatch? timer)
    {
        var evt = AutomaticMessageCatalog.Find(rule.Trigger);
        if (evt is null || !CanDispatchProgress(rule, fact))
        {
            yield break;
        }

        string Render(StreamingPlatform? platform) => MessageTemplate.For(rule.Text)
            .WithValues(timer?.Values(platform) ?? fact.TemplateValues).Render();
        var text = Render(null);
        if (rule.PreserveLegacyChatComposition && composeLegacySourceReply is not null
            && rule.Destinations.Any(destination => destination.Kind == AutomaticMessageDestinationKind.SourceChat)
            && rule.Destinations.All(destination => destination.Kind is AutomaticMessageDestinationKind.SourceChat or AutomaticMessageDestinationKind.Overlay)
            && composeLegacySourceReply(rule.Destinations.Any(destination => destination.Kind == AutomaticMessageDestinationKind.Overlay)
                ? rule : rule with { ImageId = null }, text))
        {
            yield break;
        }

        if (fact.Trigger == AutomaticMessageTrigger.ObsOutputStopped && fact.SourceChannel is null
            && rule.Destinations.Any(destination => destination.Kind == AutomaticMessageDestinationKind.SourceChat))
        {
            yield return ReportAsync(rule, fact, null, $"Выход OBS «{fact.ObsOutputName}»",
                AutomaticMessageOutcome.Skipped, "Привяжите выход OBS к каналу YouTube для отправки в его чат.");
        }

        var channels = rule.Destinations.SelectMany(destination =>
            ResolveChannels(destination, fact, rule.Unavailable == AutomaticMessageUnavailable.WaitForChat)).Distinct().ToArray();
        var includesOverlay = rule.Destinations.Any(destination => destination.Kind == AutomaticMessageDestinationKind.Overlay);
        var overlayAfterTimerDelivery = includesOverlay && rule.PreserveLegacyChatComposition
            && rule.Trigger == AutomaticMessageTrigger.Timer
            && rule.Destinations.Any(destination => destination.Kind == AutomaticMessageDestinationKind.ProfileChats)
            && rule.Destinations.All(destination => destination.Kind is AutomaticMessageDestinationKind.ProfileChats or AutomaticMessageDestinationKind.Overlay);
        var overlayPublished = 0;
        Task PublishAfterChatAsync(string deliveredText) => Interlocked.Exchange(ref overlayPublished, 1) == 0
            ? PublishOverlayAsync(rule, fact, deliveredText, timer: null)
            : Task.CompletedTask;

        var mark = new CommandResponseMark($"automatic:{rule.Id:N}", CommandResponseTarget.Chat);
        var routes = channels.Select(channel =>
        {
            var streamId = GetStreamId(channel, fact);
            return (Channel: channel, StreamId: streamId, Origin: ResolveOrigin(channel, fact, streamId));
        }).ToArray();
        foreach (var (channel, streamId, origin) in routes)
        {
            if (fact.Trigger == AutomaticMessageTrigger.ObsOutputStopped && channel == fact.SourceChannel && origin is null)
            {
                yield return ReportAsync(rule, fact, channel, catalog.ResolveDisplayName(channel) ?? channel.ChannelId,
                    AutomaticMessageOutcome.Skipped, "Чат остановленного эфира недоступен. Проверьте привязку выхода OBS и доступ к чату.");
                continue;
            }

            yield return SendAsync(new(rule, fact, channel, streamId, timer is null ? text : Render(channel.Platform),
                    evt.SendCategory, mark, timer?.ChatResult, overlayAfterTimerDelivery ? PublishAfterChatAsync : null), origin,
                mayWait: rule.Unavailable == AutomaticMessageUnavailable.WaitForChat);
        }

        if (includesOverlay && !overlayAfterTimerDelivery
            && (!string.IsNullOrWhiteSpace(text) || OverlayImageStore.IsId(rule.ImageId)))
        {
            yield return PublishOverlayAsync(rule, fact, text, timer);
        }
    }

    private bool CanDispatchProgress(AutomaticMessageRule rule, AutomaticMessageFact fact)
    {
        if (rule.Trigger != AutomaticMessageTrigger.PollProgress || fact.SubjectId is not { } subject
            || rule.IntervalSeconds is not { } interval)
        {
            return true;
        }

        var key = (rule.Id, subject);
        if (!_lastProgress.TryGetValue(key, out var previous))
        {
            return _lastProgress.TryAdd(key, fact.ObservedAt);
        }

        return (fact.ObservedAt - previous).TotalSeconds >= interval
            && _lastProgress.TryUpdate(key, fact.ObservedAt, previous);
    }

    private IEnumerable<ChannelKey> ResolveChannels(
        AutomaticMessageDestination destination, AutomaticMessageFact fact, bool mayWait)
    {
        switch (destination.Kind)
        {
            case AutomaticMessageDestinationKind.SourceChat when fact.SourceChannel is { } origin:
                yield return origin;
                break;
            case AutomaticMessageDestinationKind.Channel when destination.Channel is { IsValid: true } channel:
                yield return channel;
                break;
            case AutomaticMessageDestinationKind.ProfileChats:
                foreach (var id in profileTargets.GetTargetPlatforms(fact.ProfileId))
                {
                    if (GetSelectedChannel(id) is { } profileChannel)
                    {
                        yield return profileChannel;
                    }
                }

                break;
            case AutomaticMessageDestinationKind.ConnectedChats:
                foreach (var platform in mayWait ? platforms.All.Where(platform => platform.IsEnabled) : platforms.GetConnected())
                {
                    if (GetSelectedChannel(platform.Id) is { } connectedChannel)
                    {
                        yield return connectedChannel;
                    }
                }

                break;
        }
    }

    public ChannelKey? GetSelectedChannel(StreamingPlatform platform) =>
        bindings.GetBinding(platform)?.Key ?? catalog.GetActiveChannel(platform)?.Key;

    public string? GetStreamId(ChannelKey channel, AutomaticMessageFact? fact = null)
    {
        if (fact?.SourceChannel == channel && fact.SourceStreamId is { } source)
        {
            return source;
        }

        if (channel.Platform == StreamingPlatform.YouTube)
        {
            var broadcast = youtube?.GetActiveBroadcast(channel);
            return string.Equals(broadcast?.ChannelId, channel.ChannelId, StringComparison.Ordinal) ? broadcast?.VideoId : null;
        }

        return bindings.GetBinding(channel.Platform)?.Key == channel ? platforms.Find(channel.Platform)?.StreamStatus.CurrentStream?.Id : null;
    }

    internal Task RetryWaitingAsync(StreamingPlatform platform)
    {
        return Task.WhenAll(_waiting.Where(entry => entry.Value.Channel.Platform == platform)
            .Select(entry => ResumeAsync(entry.Key, entry.Value)));
    }

    internal Task FinishWaitingAsync(StreamingPlatform platform, string? channelId, DateTimeOffset endedAt)
    {
        var channel = ChannelKey.FromId(platform, channelId) ?? GetSelectedChannel(platform);
        return Task.WhenAll(_waiting
            .Where(entry => entry.Value.Channel == channel && entry.Value.Fact.ObservedAt <= endedAt)
            .Select(entry => CancelWaitingAsync(entry.Key)));
    }

    private Task ResumeAsync(Guid attempt, PendingSend item)
    {
        var currentStream = GetStreamId(item.Channel);
        if (currentStream is null)
        {
            return Task.CompletedTask;
        }

        if (!string.Equals(item.StreamId, currentStream, StringComparison.Ordinal))
        {
            return CancelWaitingAsync(attempt);
        }

        var origin = ResolveOrigin(item.Channel, item.Fact, item.StreamId);
        return origin is not null && _waiting.TryRemove(attempt, out _)
            ? SendAsync(item, origin, mayWait: true)
            : Task.CompletedTask;
    }

    private Task CancelWaitingAsync(Guid attempt)
    {
        if (!_waiting.TryRemove(attempt, out var item))
        {
            return Task.CompletedTask;
        }

        var label = catalog.ResolveDisplayName(item.Channel) ?? item.Channel.ChannelId;
        return ReportAsync(item.Rule, item.Fact, item.Channel, label, AutomaticMessageOutcome.Skipped, "Исходный эфир завершился");
    }

    private ChatOrigin? ResolveOrigin(ChannelKey channel, AutomaticMessageFact fact, string? streamId)
    {
        if (channel == fact.SourceChannel && !string.IsNullOrWhiteSpace(fact.SourceChatId))
        {
            return new(channel, fact.SourceChatId);
        }

        if (channel == fact.SourceChannel && fact.Trigger == AutomaticMessageTrigger.ObsOutputStopped)
        {
            return null;
        }

        if (channel.Platform == StreamingPlatform.YouTube)
        {
            var broadcast = youtube?.GetActiveBroadcast(channel);
            return !string.IsNullOrWhiteSpace(broadcast?.LiveChatId)
                && string.Equals(broadcast.ChannelId, channel.ChannelId, StringComparison.Ordinal)
                && (streamId is null || string.Equals(streamId, broadcast.VideoId, StringComparison.Ordinal))
                ? new(channel, broadcast.LiveChatId)
                : null;
        }

        return channel.Platform == StreamingPlatform.Twitch
            ? new(channel, channel.ChannelId)
            : bindings.GetBinding(channel.Platform) is { } binding && binding.Key == channel
            ? new(channel, binding.Key.ChannelId)
            : null;
    }

    private async Task SendAsync(PendingSend item, ChatOrigin? origin, bool mayWait)
    {
        var label = catalog.ResolveDisplayName(item.Channel) ?? item.Channel.ChannelId;
        var result = new ChatAccountSendResult(ChatEnqueueResult.NotConnected, ChatDeliveryStatus.ChatUnavailable);
        try
        {
            if (platforms.TryGet(item.Channel.Platform, out var platform) && platform.IsEnabled)
            {
                var send = origin is not null && (platform.IsConnected || item.Fact.Trigger == AutomaticMessageTrigger.ObsOutputStopped)
                    ? platform.Messenger.SendTrackedTo(origin, item.Text, item.Category, item.Mark)
                    : new(ChatEnqueueResult.NotConnected);

                if (send.Delivery is not null)
                {
                    item.Result?.Invoke(item.Channel, new(send.EnqueueResult), true);
                }

                if (mayWait && send.EnqueueResult == ChatEnqueueResult.NotConnected && send.Delivery is null
                    && !string.IsNullOrWhiteSpace(item.StreamId)
                    && string.Equals(item.StreamId, GetStreamId(item.Channel), StringComparison.Ordinal))
                {
                    _waiting.TryAdd(Guid.NewGuid(), item);
                    return;
                }

                result = send.Delivery is { } delivery ? await delivery.ConfigureAwait(false) : new(send.EnqueueResult);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Не удалось подтвердить автосообщение «{Rule}» для {Destination}", item.Rule.Name, label);
            result = new(ChatEnqueueResult.Queued, ChatDeliveryStatus.Unconfirmed);
        }

        var (outcome, detail) = Describe(result);
        item.Result?.Invoke(item.Channel, result, false);
        await ReportAsync(item.Rule, item.Fact, item.Channel, label, outcome, detail).ConfigureAwait(false);
        if (outcome == AutomaticMessageOutcome.Accepted && item.PublishOverlayAfterDelivery is { } publish)
        {
            await publish(item.Text).ConfigureAwait(false);
        }
    }

    private Task PublishOverlayAsync(AutomaticMessageRule rule, AutomaticMessageFact fact, string text, TimerDispatch? timer)
    {
        var mark = new CommandResponseMark($"automatic:{rule.Id:N}", CommandResponseTarget.Overlay).WithImage(rule.ImageId);
        var platform = fact.SourceChannel?.Platform ?? StreamingPlatform.Twitch;
        var accepted = overlay.TryAddChatMessage(new ChatMessageData
        {
            Platform = platform,
            Channel = fact.SourceChannel?.ChannelId ?? string.Empty,
            ChannelId = fact.SourceChannel?.ChannelId ?? string.Empty,
            MessageId = $"automatic:{Guid.NewGuid():N}",
            Timestamp = clock.GetUtcNow().UtcDateTime,
            DisplayName = platforms.Find(platform)?.BotIdentity?.DisplayName ?? "Бот",
            Message = text,
            MessageType = ChatMessageType.BotResponse,
            CommandResponse = mark,
            IsBot = true,
        });
        timer?.OverlayResult(accepted);
        return ReportAsync(rule, fact, null, "Оверлей OBS",
            accepted ? AutomaticMessageOutcome.Accepted : AutomaticMessageOutcome.Rejected,
            accepted ? "Передано в очередь оверлея" : "Очередь оверлея недоступна");
    }

    private Task ReportAsync(
        AutomaticMessageRule rule, AutomaticMessageFact fact, ChannelKey? channel, string destination,
        AutomaticMessageOutcome outcome, string detail)
    {
        logger.LogInformation("Автосообщение «{Rule}» ({RuleId}), событие {Trigger} в {SourceTime:O}, адресат {Platform} · {Destination} ({ChannelId}): {Result}",
            rule.Name, rule.Id, fact.Trigger, fact.ObservedAt, channel?.Platform, destination, channel?.ChannelId, detail);
        return events.PublishAsync(new AutomaticMessageDelivered(rule.Id, rule.Name, fact.Trigger, fact.ObservedAt, channel, destination, outcome, detail));
    }

    internal static (AutomaticMessageOutcome Outcome, string Detail) Describe(ChatAccountSendResult result) =>
        result.DeliveryStatus switch
        {
            ChatDeliveryStatus.Sent => (AutomaticMessageOutcome.Accepted, "Площадка приняла сообщение"),
            ChatDeliveryStatus.ChatUnavailable => (AutomaticMessageOutcome.Skipped, "Чат эфира недоступен или закрыт"),
            ChatDeliveryStatus.Unconfirmed => (AutomaticMessageOutcome.Unknown, "Площадка не подтвердила результат"),
            ChatDeliveryStatus.AuthorizationRequired => (AutomaticMessageOutcome.Rejected, "Нет разрешения на отправку в чат"),
            ChatDeliveryStatus.Rejected => (AutomaticMessageOutcome.Rejected, "Площадка отклонила сообщение"),
            ChatDeliveryStatus.None when result.EnqueueResult == ChatEnqueueResult.Queued =>
                (AutomaticMessageOutcome.Unknown, "Площадка не подтвердила результат"),
            ChatDeliveryStatus.None when result.EnqueueResult == ChatEnqueueResult.NotConnected =>
                (AutomaticMessageOutcome.Skipped, "Чат эфира не подключён"),
            _ => (AutomaticMessageOutcome.Rejected, ChatEnqueueResults.DescribeRefusal(result.EnqueueResult)),
        };

    private sealed record PendingSend(
        AutomaticMessageRule Rule, AutomaticMessageFact Fact, ChannelKey Channel, string? StreamId,
        string Text, ChatSendCategory Category, CommandResponseMark Mark,
        Action<ChannelKey, ChatAccountSendResult, bool>? Result,
        Func<string, Task>? PublishOverlayAfterDelivery);

    internal sealed record TimerDispatch(
        Func<StreamingPlatform?, IReadOnlyDictionary<string, string>> Values,
        Action<ChannelKey, ChatAccountSendResult, bool> ChatResult,
        Action<bool> OverlayResult);
}

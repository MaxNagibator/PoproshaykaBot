using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Settings;

namespace PoproshaykaBot.Core.Chat.AutomaticMessages;

internal static class LegacyAutomaticMessageRules
{
    public static void Import(AutomaticMessageSettings target, AppSettings settings, PollChatTemplatesSettings polls)
    {
        var chat = settings.ChatMessages;
        var broadcast = settings.Twitch.AutoBroadcast;
        var rules = target.Rules;
        rules.Add(Chat(AutomaticMessageTrigger.FirstViewerMessage, BotMessageKeys.Welcome, chat.WelcomeEnabled, chat.Welcome)
            with { PreserveLegacyChatComposition = true });
        var farewell = Chat(AutomaticMessageTrigger.ViewerFarewell, BotMessageKeys.Farewell, chat.FarewellEnabled, chat.Farewell)
            with { PreserveLegacyChatComposition = true };
        rules.Add(farewell);
        target.FarewellCommandRuleId = farewell.Id;
        rules.Add(Chat(AutomaticMessageTrigger.BotConnected, BotMessageKeys.Connect, chat.ConnectionEnabled, chat.Connection)
            with { Unavailable = AutomaticMessageUnavailable.WaitForChat });
        rules.Add(Chat(AutomaticMessageTrigger.BotDisconnecting, BotMessageKeys.Disconnect, chat.DisconnectionEnabled, chat.Disconnection)
            with { PreserveLegacyChatComposition = true });
        rules.Add(Stream(AutomaticMessageTrigger.StreamStarted, BotMessageKeys.StreamStart, broadcast.StreamStartMessage)
            with { Unavailable = AutomaticMessageUnavailable.WaitForChat });
        rules.Add(Stream(AutomaticMessageTrigger.StreamEnded, BotMessageKeys.StreamStop, broadcast.StreamStopMessage));
        rules.Add(Stream(AutomaticMessageTrigger.StreamStatisticsReady, BotMessageKeys.StreamStats, broadcast.StreamEndStatsMessage));
        rules.Add(Chat(AutomaticMessageTrigger.PointsRemoved, BotMessageKeys.Punishment, chat.PunishmentEnabled, chat.PunishmentMessage)
            with { Conditions = new() { RequireActiveSourceChannel = true } });
        rules.Add(Chat(AutomaticMessageTrigger.PointsAdded, BotMessageKeys.Reward, chat.RewardEnabled, chat.RewardMessage)
            with { Conditions = new() { RequireActiveSourceChannel = true } });
        rules.Add(Poll(AutomaticMessageTrigger.PollStarted, BotMessageKeys.PollStart, polls.StartEnabled, polls.StartTemplate));
        rules.Add(Poll(AutomaticMessageTrigger.PollProgress, BotMessageKeys.PollProgress, polls.ProgressEnabled, polls.ProgressTemplate)
            with { IntervalSeconds = Math.Clamp(polls.ProgressAnnounceIntervalSeconds, 15, 3600) });
        rules.Add(Poll(AutomaticMessageTrigger.PollEnded, BotMessageKeys.PollEnd, polls.EndEnabled, polls.EndTemplate));
        rules.Add(Poll(AutomaticMessageTrigger.PollTerminated, BotMessageKeys.PollTerminated, polls.TerminatedEnabled, polls.TerminatedTemplate));
        rules.Add(Poll(AutomaticMessageTrigger.PollArchived, BotMessageKeys.PollArchived, polls.ArchivedEnabled, polls.ArchivedTemplate));
        rules.AddRange(broadcast.Broadcasts.Select(Timer));
        target.TimersEnabled = broadcast.AutoBroadcastEnabled;
        target.ImportedLegacyRules = true;

        AutomaticMessageRule Chat(AutomaticMessageTrigger trigger, string key, bool enabled, string text) =>
            Create(trigger, key, enabled, text, chat, AutomaticMessageDestinationKind.SourceChat);

        AutomaticMessageRule Stream(AutomaticMessageTrigger trigger, string key, string text) =>
            Create(trigger, key, broadcast.StreamStatusNotificationsEnabled, text, broadcast, AutomaticMessageDestinationKind.ConnectedChats);

        AutomaticMessageRule Poll(AutomaticMessageTrigger trigger, string key, bool enabled, string text) =>
            Create(trigger, key, enabled, text, polls, AutomaticMessageDestinationKind.SourceChat);
    }

    private static AutomaticMessageRule Create(
        AutomaticMessageTrigger trigger, string key, bool enabled, string text, BotImageSettings images,
        AutomaticMessageDestinationKind destination)
    {
        var image = images.ImageFor(key);
        return new()
        {
            Name = AutomaticMessageCatalog.Find(trigger)!.Name,
            Trigger = trigger,
            Enabled = enabled,
            Text = text,
            ImageId = image,
            Destinations = Destinations(destination, image is not null),
        };
    }

    private static AutomaticMessageRule Timer(ScheduledBroadcastMessage message) => new()
    {
        Id = message.Id,
        Name = message.Name,
        Enabled = message.Enabled,
        Trigger = AutomaticMessageTrigger.Timer,
        IntervalSeconds = (int)Math.Clamp(message.IntervalMinutes * 60L, 60, int.MaxValue),
        Text = message.MessageTemplate,
        ImageId = message.OverlayImageId,
        Conditions = new() { Profiles = message.BroadcastProfileIds },
        Destinations = Destinations(AutomaticMessageDestinationKind.ProfileChats, message.ShowInOverlay),
        PreserveLegacyChatComposition = true,
    };

    private static AutomaticMessageDestination[] Destinations(AutomaticMessageDestinationKind primary, bool overlay) =>
        overlay ? [new(primary), new(AutomaticMessageDestinationKind.Overlay)] : [new(primary)];
}

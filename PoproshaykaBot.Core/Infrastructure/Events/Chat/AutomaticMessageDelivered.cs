using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Infrastructure.Events.Chat;

public sealed record AutomaticMessageDelivered(
    Guid RuleId,
    string RuleName,
    AutomaticMessageTrigger Trigger,
    DateTimeOffset SourceTime,
    ChannelKey? Channel,
    string Destination,
    AutomaticMessageOutcome Outcome,
    string Detail) : EventBase;

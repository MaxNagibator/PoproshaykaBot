using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Chat.Commands;

[JsonConverter(typeof(CommandAccessLevelJsonConverter))]
public enum CommandAccessLevel
{
    Everyone = 0,
    Moderators = 1,
    Broadcaster = 2,
}

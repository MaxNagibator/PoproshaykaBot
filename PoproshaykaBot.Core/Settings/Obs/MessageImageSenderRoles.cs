using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Settings.Obs;

[Flags]
[JsonConverter(typeof(MessageImageSenderRolesJsonConverter))]
public enum MessageImageSenderRoles
{
    None = 0,
    Broadcaster = 1,
    Moderator = 2,
    Vip = 4,
    Subscriber = 8,
    Everyone = 16,
    Bot = 32,
}

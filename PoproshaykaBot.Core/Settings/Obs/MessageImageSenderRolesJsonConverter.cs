using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Settings.Obs;

public sealed class MessageImageSenderRolesJsonConverter : JsonConverter<MessageImageSenderRoles>
{
    public override MessageImageSenderRoles Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt32(out var number)
                ? (MessageImageSenderRoles)number
                : throw new JsonException("Роли отправителей картинок вне диапазона Int32");
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Роли отправителей картинок ожидаются числом или строкой, получено {reader.TokenType}");
        }

        var roles = MessageImageSenderRoles.None;

        foreach (var part in (reader.GetString() ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (Enum.TryParse<MessageImageSenderRoles>(part, true, out var flag))
            {
                roles |= flag;
            }
        }

        return roles;
    }

    public override void Write(Utf8JsonWriter writer, MessageImageSenderRoles value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}

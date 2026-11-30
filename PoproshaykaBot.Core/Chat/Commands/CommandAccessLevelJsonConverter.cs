using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Chat.Commands;

public sealed class CommandAccessLevelJsonConverter : JsonConverter<CommandAccessLevel>
{
    public override CommandAccessLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt32(out var number)
                ? (CommandAccessLevel)number
                : throw new JsonException("Уровень прав команды вне диапазона Int32");
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Уровень прав команды ожидается числом или строкой, получено {reader.TokenType}");
        }

        var raw = reader.GetString()?.Trim();

        if (string.IsNullOrEmpty(raw))
        {
            throw new JsonException("Уровень прав команды не может быть пустой строкой");
        }

        return Enum.TryParse<CommandAccessLevel>(raw, true, out var parsed)
            ? parsed
            : CommandAccessLevel.Broadcaster;
    }

    public override void Write(Utf8JsonWriter writer, CommandAccessLevel value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue((int)value);
    }
}

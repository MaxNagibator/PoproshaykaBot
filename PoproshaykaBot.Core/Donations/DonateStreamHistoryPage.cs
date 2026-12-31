using System.Globalization;
using System.Text.Json;

namespace PoproshaykaBot.Core.Donations;

public sealed record DonateStreamHistoryEntry(
    string Uid, string? Date, string? Nickname, string? Message, decimal? Amount, bool? IsManual);

public sealed record DonateStreamHistoryPage(int Number, int Last, int Total, IReadOnlyList<DonateStreamHistoryEntry> Entries)
{
    public static DonateStreamHistoryPage Parse(JsonElement body)
    {
        var response = body.GetProperty("response");
        var page = response.GetProperty("current_page").GetInt32();
        var last = response.GetProperty("last_page").GetInt32();
        var total = response.GetProperty("total").GetInt32();
        var entries = response.GetProperty("data").EnumerateArray().Select(ReadEntry).ToArray();
        if (page < 1 || last < page || total < entries.Length || (entries.Length == 0 && total != 0))
        {
            throw new InvalidDataException("Некорректная нумерация страниц истории Donate.Stream.");
        }

        return new(page, last, total, entries);
    }

    public static DonateStreamHistoryEntry ReadEntry(JsonElement row)
    {
        var id = row.GetProperty("uid");
        var uid = id.ValueKind == JsonValueKind.Number ? id.GetRawText() : id.GetString();
        if (string.IsNullOrWhiteSpace(uid))
        {
            throw new InvalidDataException("В истории Donate.Stream есть запись без uid.");
        }

        decimal? amount = null;
        if (row.TryGetProperty("sum", out var sum) && sum.ValueKind != JsonValueKind.Null)
        {
            var value = sum.ValueKind == JsonValueKind.String ? sum.GetString() : sum.GetRawText();
            if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var parsed))
            {
                throw new InvalidDataException("Нераспознанный формат суммы Donate.Stream.");
            }

            amount = parsed;
        }

        bool? manual = row.TryGetProperty("is_hand", out var hand) ? hand.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when hand.TryGetInt32(out var n) && n is 0 or 1 => n == 1,
            _ => null,
        } : null;
        return new(uid, Text(row, "date"), Text(row, "nickname"), Text(row, "message"), amount, manual);
    }

    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) ? value.GetString() : null;
}

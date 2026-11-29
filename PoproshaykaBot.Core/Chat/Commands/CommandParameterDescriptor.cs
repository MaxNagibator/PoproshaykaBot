using PoproshaykaBot.Core.Settings;
using System.Globalization;

namespace PoproshaykaBot.Core.Chat.Commands;

public sealed class CommandParameterDescriptor
{
    private static readonly CultureInfo RussianCulture = CultureInfo.GetCultureInfo("ru-RU");

    public CommandParameterDescriptor(
        string label,
        string hint,
        CommandParameterKind kind,
        Func<AppSettings, string> read,
        Action<AppSettings, string> write,
        Func<string, string?>? validate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(hint);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(write);

        Label = label;
        Hint = hint;
        Kind = kind;
        Read = read;
        Write = write;
        Validate = validate;
    }

    public string Label { get; }

    public string Hint { get; }

    public CommandParameterKind Kind { get; }

    public Func<AppSettings, string> Read { get; }

    public Action<AppSettings, string> Write { get; }

    public Func<string, string?>? Validate { get; }

    public static string FormatNumber(decimal value)
    {
        return value.ToString(RussianCulture);
    }

    public static bool TryParseNumber(string text, out decimal value)
    {
        var trimmed = text.Trim();

        return decimal.TryParse(trimmed, NumberStyles.Number, RussianCulture, out value)
            || decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    public static decimal ParseNumber(string text, decimal fallback)
    {
        return TryParseNumber(text, out var value) ? value : fallback;
    }

    public static string TrimOrDefault(string text, string fallback)
    {
        var trimmed = text.Trim();

        return trimmed.Length > 0 ? trimmed : fallback;
    }

    public static IReadOnlyList<string> SplitList(string text)
    {
        return text
            .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

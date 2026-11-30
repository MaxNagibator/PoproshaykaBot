namespace PoproshaykaBot.Core.Obs;

public static class ObsOutputNames
{
    public const string PrimaryStreamDisplayName = "Основной выход";

    private static readonly HashSet<string> PrimaryStreamAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        PrimaryStreamDisplayName,
        "primary",
        "primary_stream",
        "main",
        "adv_stream",
        "simple_stream",
        "default_stream",
    };

    private static readonly HashSet<string> IgnoredStandardOutputNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "adv_stream",
        "simple_stream",
        "default_stream",
        "adv_file_output",
        "simple_file_output",
        "adv_ffmpeg_output",
        "replay_buffer",
        "virtualcam_output",
    };

    public static bool IsPrimaryStreamAlias(string? name)
    {
        return !string.IsNullOrWhiteSpace(name) && PrimaryStreamAliases.Contains(name.Trim());
    }

    public static bool IsIgnoredStandardOutput(string? rawName)
    {
        return string.IsNullOrWhiteSpace(rawName) || IgnoredStandardOutputNames.Contains(rawName.Trim());
    }

    public static string? NormalizeBinding(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public static bool AreEquivalent(string? first, string? second)
    {
        var a = NormalizeBinding(first);
        var b = NormalizeBinding(second);
        if (a is null || b is null)
        {
            return false;
        }

        if (IsPrimaryStreamAlias(a) && IsPrimaryStreamAlias(b))
        {
            return true;
        }

        return !IsPrimaryStreamAlias(a)
            && !IsPrimaryStreamAlias(b)
            && Matches(a, b, isPrimaryStream: false);
    }

    public static bool Matches(string? boundOutputName, string? eventOutputName, bool isPrimaryStream)
    {
        var bound = NormalizeBinding(boundOutputName);
        if (bound is null)
        {
            return false;
        }

        if (isPrimaryStream)
        {
            return IsPrimaryStreamAlias(bound);
        }

        var eventName = NormalizeBinding(eventOutputName);
        if (eventName is null || IsPrimaryStreamAlias(bound))
        {
            return false;
        }

        var normalizedBound = ObsMultistreamOutputsClient.NormalizeOutputName(bound);
        var normalizedEvent = ObsMultistreamOutputsClient.NormalizeOutputName(eventName);
        return string.Equals(normalizedBound, normalizedEvent, StringComparison.OrdinalIgnoreCase)
            || string.Equals(bound, eventName, StringComparison.OrdinalIgnoreCase);
    }
}

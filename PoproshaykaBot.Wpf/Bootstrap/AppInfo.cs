using System.Reflection;

namespace PoproshaykaBot.Wpf.Bootstrap;

public static class AppInfo
{
    public const string Name = "PoproshaykaBot";
    public const string RepoSlug = "MaxNagibator/PoproshaykaBot";
    public const string RepositoryUrl = "https://github.com/" + RepoSlug;
    public const string ReleasesUrl = RepositoryUrl + "/releases";

    public const string LogFilePrefix = "bot_log_";
    public const string LogFileGlob = LogFilePrefix + "*.log";

    public const string SessionStartMarker = Name + ".Wpf запускается";

    private static readonly string? InformationalVersion =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    public static string Version { get; } = ResolveVersion();
    public static string? Commit { get; } = ResolveCommit();

    private static string ResolveVersion()
    {
        var assembly = typeof(AppInfo).Assembly;
        var informational = InformationalVersion;

        if (string.IsNullOrWhiteSpace(informational))
        {
            return assembly.GetName().Version?.ToString() ?? "–";
        }

        var plusIndex = informational.IndexOf('+');
        return plusIndex >= 0 ? informational[..plusIndex] : informational;
    }

    private static string? ResolveCommit()
    {
        var metadata = InformationalVersion?.Split('+', 2);
        return metadata is [_, { Length: 40 } commit] && commit.All(Uri.IsHexDigit) ? commit : null;
    }
}

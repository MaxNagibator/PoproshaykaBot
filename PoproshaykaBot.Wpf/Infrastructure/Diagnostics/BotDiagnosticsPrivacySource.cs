using KeepShell.Bootstrap;
using KeepShell.Diagnostics;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using Serilog.Events;
using System.IO;
using System.Text.RegularExpressions;

namespace PoproshaykaBot.Wpf.Infrastructure.Diagnostics;

public sealed partial class BotDiagnosticsPrivacySource(
    KeepShellLoggingOptions logging,
    SettingsManager settings,
    DebugChannelStore debugChannels,
    ChannelCatalogStore catalog,
    YouTubeSettingsStore youTube,
    IEnumerable<IPlatformAccountDirectory> accountDirectories,
    UserStatisticsRepository statistics,
    WpfLogSink? liveLogs = null)
{
    internal DiagnosticsPrivacyFacts Collect(ILogger logger)
    {
        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var messages = new HashSet<string>(StringComparer.Ordinal);

        AddName(channels, settings.Current.Twitch.Channel);
        AddName(channels, youTube.Load().Channel);
        AddName(channels, debugChannels.Load().Channel);
        foreach (var channel in debugChannels.LoadRecent())
        {
            AddName(channels, channel.Login);
        }

        foreach (var channel in catalog.Load().Channels)
        {
            AddName(channels, channel.Handle);
            AddName(channels, channel.DisplayName);
            foreach (var alias in channel.KnownAliases)
            {
                AddName(channels, alias);
            }
        }

        foreach (var account in accountDirectories.SelectMany(directory => directory.ListAccounts()))
        {
            AddName(users, account.DisplayName);
        }

        foreach (var viewer in statistics.GetAll())
        {
            AddName(users, viewer.Name);
        }

        foreach (var entry in BotDiagnosticLog.Read(logging, logger))
        {
            var match = PrivateLogEntry().Match(entry.Message);
            if (match.Success)
            {
                AddName(channels, match.Groups["channel"].Value);
                AddName(users, match.Groups["user"].Value);
                AddMessage(messages, match.Groups["text"].Value);
            }
        }

        foreach (var entry in liveLogs?.Snapshot() ?? [])
        {
            foreach (var name in new[] { "Channel", "ChannelLogin", "BroadcasterLogin", "BroadcasterDisplayName" })
            {
                AddName(channels, ReadScalar(entry, name));
            }

            foreach (var name in new[] { "Username", "UserLogin", "BotLogin", "DisplayName" })
            {
                AddName(users, ReadScalar(entry, name));
            }

            if (PrivateLogEntry().IsMatch(entry.RenderMessage()))
            {
                AddMessage(messages, ReadScalar(entry, "Message"));
            }
        }

        return new([.. channels.Order(StringComparer.OrdinalIgnoreCase)],
            [.. users.Order(StringComparer.OrdinalIgnoreCase)], [.. messages]);
    }

    private static string? ReadScalar(LogEvent entry, string property) =>
        entry.Properties.TryGetValue(property, out var value) && value is ScalarValue { Value: string text } ? text : null;

    private static void AddName(HashSet<string> names, string? value)
    {
        var name = value?.Trim().TrimStart('@', '#');
        if (string.IsNullOrWhiteSpace(name) || name == SettingsDescriber.Unset)
        {
            return;
        }

        names.Add(name);
        names.Add("@" + name);
    }

    private static void AddMessage(HashSet<string> messages, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        messages.Add(value);
        using var reader = new StringReader(value);
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                messages.Add(line);
            }
        }
    }

    [GeneratedRegex("""
        ^(?:
            ChatSender:\ (?:сообщение|ответ)\ отправлен(?:о)?\ в\ канал\ (?<channel>\S+)(?:\ на\ сообщение\ \S+)?\ –\ (?<text>[\s\S]*)
          | Режим\ наблюдателя\ \((?<channel>[^)\r\n]+)\):\ сообщение\ не\ отправлено\ –\ (?<text>[\s\S]*)
          | \[Бот,\ эхо\]\ (?<user>[^:\r\n]+):\ (?<text>[\s\S]*)
          | \[Бот\]\ сообщение\ от\ (?<user>[^\r\n]+?)\ обработано\ \(
          | Команда\ \S+\ (?:выполнена|отклонена)\ для\ (?<user>[^,:\r\n]+)[,:]
        )
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, 5000)]
    private static partial Regex PrivateLogEntry();
}

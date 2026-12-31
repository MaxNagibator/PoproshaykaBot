using KeepShell.Bootstrap;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PoproshaykaBot.Wpf.Infrastructure.Diagnostics;

internal static partial class BotDiagnosticLog
{
    public const string OutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] [run:{RunId:l}] {Message:lj}{NewLine}{Exception}";

    internal sealed class RunEnricher : ILogEventEnricher
    {
        private string _runId = Guid.NewGuid().ToString("N");

        public Guid RunId => Guid.ParseExact(Volatile.Read(ref _runId), "N");

        public void BeginNextRun() => Volatile.Write(ref _runId, Guid.NewGuid().ToString("N"));

        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("RunId", Volatile.Read(ref _runId)));
    }

    internal sealed record Entry(Guid? RunId, DateTimeOffset? Timestamp, string Line, string Message);

    public static IEnumerable<Entry> Read(KeepShellLoggingOptions options, ILogger logger)
    {
        string[] paths;
        try
        {
            paths = Directory.GetFiles(options.LogsDirectory, options.FileNamePrefix + "*.log");
        }
        catch (DirectoryNotFoundException)
        {
            yield break;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Не удалось открыть папку журналов для экспорта диагностики");
            yield break;
        }

        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(path);
            var suffix = fileName.AsSpan(options.FileNamePrefix.Length);
            DateOnly? date = suffix.Length >= 8 && DateOnly.TryParseExact(suffix[..8], "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
            using var reader = OpenLog(path, logger);
            if (reader is null)
            {
                continue;
            }

            Match? header = null;
            string? firstLine = null;
            var message = new StringBuilder();
            while (ReadLine(reader, logger) is { } line)
            {
                var match = Header().Match(line);
                if (match.Success)
                {
                    if (header is not null)
                    {
                        yield return CreateEntry(header, date, firstLine!, message.ToString());
                    }

                    header = match;
                    firstLine = line;
                    message.Clear().Append(match.Groups["message"].Value);
                }
                else if (header is not null)
                {
                    message.AppendLine().Append(line);
                }
            }

            if (header is not null)
            {
                yield return CreateEntry(header, date, firstLine!, message.ToString());
            }
        }
    }

    private static StreamReader? OpenLog(string path, ILogger logger)
    {
        try
        {
            return new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Не удалось открыть журнал для экспорта диагностики");
            return null;
        }
    }

    private static string? ReadLine(StreamReader reader, ILogger logger)
    {
        try
        {
            return reader.ReadLine();
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "Не удалось дочитать журнал для экспорта диагностики");
            return null;
        }
    }

    private static Entry CreateEntry(Match header, DateOnly? date, string line, string message)
    {
        DateTimeOffset? timestamp = DateTimeOffset.TryParseExact(header.Groups["timestamp"].ValueSpan,
            "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var absolute)
            ? absolute : date is { } day && TimeOnly.TryParse(
            header.Groups["time"].ValueSpan, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? new DateTimeOffset(day.ToDateTime(time, DateTimeKind.Local)) : null;
        Guid? runId = Guid.TryParseExact(header.Groups["run"].ValueSpan, "N", out var id) ? id : null;
        return new(runId, timestamp, line, message);
    }

    [GeneratedRegex(@"^(?:(?<timestamp>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[|\[(?<time>\d{2}:\d{2}:\d{2}(?:\.\d+)?) )(?:VRB|DBG|INF|WRN|ERR|FTL)\] \[[^\]\r\n]*\] (?:\[run:(?<run>[0-9a-f]{32})\] )?(?<message>.*)$",
        RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Header();
}

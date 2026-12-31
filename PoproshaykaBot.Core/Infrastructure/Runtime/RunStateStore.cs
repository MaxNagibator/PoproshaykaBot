using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure.Persistence;
using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoproshaykaBot.Core.Infrastructure.Runtime;

public sealed class RunStateStore(string? filePath = null, TimeProvider? timeProvider = null)
{
    public const string FileName = "run-state.json";
    private const string HistoryDirectoryName = "launch-history";
    private const int RetainedLaunches = 31;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath = filePath ?? AppPaths.Combine(FileName);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();

    private RunStateRecord? _current;
    private string? _historyFilePath;

    public string FilePath => _filePath;

    public PreviousRunState BeginSession(string version, string? commit = null, ILogger? logger = null,
        RunLaunchInfo? launch = null, Guid? runId = null)
    {
        var previous = ReadPrevious(logger);
        var now = _timeProvider.GetUtcNow();
        var record = new RunStateRecord(
            Environment.ProcessId,
            now,
            string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim(),
            string.IsNullOrWhiteSpace(commit) ? null : commit.Trim(),
            RunStateStatus.Running,
            null,
            now,
            launch,
            RunId: runId ?? Guid.NewGuid());

        lock (_sync)
        {
            _current = record;
            _historyFilePath = null;
            if (launch is not null)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"run-{now.UtcTicks:D19}-{record.RunId:N}.json");
                _historyFilePath = Path.Combine(HistoryDirectory, name);
                PersistHistoryLocked(record, logger);
                PruneHistory(logger);
            }
            TryPersistLocked(record, logger);
        }

        return previous;
    }

    public void MarkFailure(RunStateStatus status, Exception? exception = null, ILogger? logger = null)
    {
        var now = _timeProvider.GetUtcNow();
        var exceptionAnchor = FormatExceptionAnchor(exception);

        lock (_sync)
        {
            var baseRecord = _current ?? new RunStateRecord(
                Environment.ProcessId,
                now,
                "unknown",
                null,
                status,
                exceptionAnchor,
                now);

            var updated = baseRecord with
            {
                Status = status,
                ExceptionType = exceptionAnchor ?? baseRecord.ExceptionType,
                UpdatedAtUtc = now,
            };

            _current = updated;
            PersistHistoryLocked(updated, logger);
            TryPersistLocked(updated, logger);
        }
    }

    public void ClearCleanExit(ILogger? logger = null, AppExitReason reason = AppExitReason.Normal)
    {
        lock (_sync)
        {
            RecordExitLocked(reason, logger);
            _current = null;
            _historyFilePath = null;

            try
            {
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(exception, "Не удалось удалить маркер запуска {FilePath}", _filePath);
            }
        }
    }

    public void RecordExit(AppExitReason reason, ILogger? logger = null)
    {
        lock (_sync)
        {
            RecordExitLocked(reason, logger);
        }
    }

    public IReadOnlyList<RunStateRecord> ReadLaunchHistory(ILogger? logger = null) =>
        ReadLaunchHistory(out _, logger);

    public IReadOnlyList<RunStateRecord> ReadLaunchHistory(out int unreadable, ILogger? logger = null)
    {
        unreadable = 0;
        var records = new List<RunStateRecord>();
        string[] paths;
        try
        {
            paths = GetHistoryFiles(HistoryDirectory).Take(RetainedLaunches).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            unreadable++;
            logger?.LogWarning(exception, "Не удалось прочитать историю запусков");
            return records;
        }

        foreach (var path in paths)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (JsonSerializer.Deserialize<RunStateRecord>(stream, JsonOptions) is { Launch: not null } record)
                {
                    records.Add(record);
                }
                else
                {
                    unreadable++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                unreadable++;
                logger?.LogWarning(exception, "Не удалось прочитать запись истории запусков");
            }
        }

        return records;
    }

    private string HistoryDirectory =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_filePath))!, HistoryDirectoryName);

    private static IOrderedEnumerable<string> GetHistoryFiles(string directory) =>
        (Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "run-*.json") : [])
        .OrderDescending(StringComparer.Ordinal);

    private void PruneHistory(ILogger? logger)
    {
        try
        {
            foreach (var path in GetHistoryFiles(HistoryDirectory).Skip(RetainedLaunches))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Length == 56 && name[4..23].All(char.IsAsciiDigit) &&
                    Guid.TryParseExact(name[24..], "N", out _))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(exception, "Не удалось удалить старые записи истории запусков");
        }
    }

    private void RecordExitLocked(AppExitReason reason, ILogger? logger)
    {
        if (_current is { } current)
        {
            _current = current with { ExitReason = reason, UpdatedAtUtc = _timeProvider.GetUtcNow() };
            PersistHistoryLocked(_current, logger);
        }
    }

    private void PersistHistoryLocked(RunStateRecord record, ILogger? logger)
    {
        if (_historyFilePath is not { } path)
        {
            return;
        }

        try
        {
            AtomicFile.Save(path, JsonSerializer.Serialize(record, JsonOptions), keepBackup: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(exception, "Не удалось записать историю запусков");
        }
    }

    internal static string? FormatExceptionAnchor(Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        var typeName = exception.GetType().FullName ?? exception.GetType().Name;
        var frame = ExtractTopFrame(exception);

        return string.IsNullOrEmpty(frame) ? typeName : $"{typeName} @ {frame}";
    }

    internal static string? ExtractTopFrame(Exception exception)
    {
        try
        {
            var trace = new StackTrace(exception, fNeedFileInfo: false);

            foreach (var frame in trace.GetFrames())
            {
                var method = frame.GetMethod();

                if (method is null)
                {
                    continue;
                }

                var owner = method.DeclaringType?.Name;

                return string.IsNullOrEmpty(owner) ? method.Name : $"{owner}.{method.Name}";
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    private PreviousRunState ReadPrevious(ILogger? logger)
    {
        if (!File.Exists(_filePath))
        {
            return PreviousRunState.Clean;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var record = JsonSerializer.Deserialize<RunStateRecord>(json, JsonOptions);

            return new(WasUnclean: true, record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogWarning(exception, "Обнаружен маркер прошлого запуска {FilePath}, но прочитать его не удалось", _filePath);

            return new(WasUnclean: true, Record: null);
        }
    }

    private void TryPersistLocked(RunStateRecord record, ILogger? logger)
    {
        try
        {
            var json = JsonSerializer.Serialize(record, JsonOptions);
            AtomicFile.Save(_filePath, json, logger, keepBackup: false);
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Не удалось записать маркер запуска {FilePath}", _filePath);
        }
    }
}

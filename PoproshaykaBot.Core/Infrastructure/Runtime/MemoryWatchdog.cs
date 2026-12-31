using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Diagnostics;
using System.Diagnostics;

namespace PoproshaykaBot.Core.Infrastructure.Runtime;

public sealed class MemoryWatchdog : IDisposable
{
    private const long BytesPerMb = 1024 * 1024;

    private const long SelfThresholdMb = 1024;

    private const long TotalThresholdMb = 2048;

    private const int LogEveryNthCheck = 300;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger;

    private readonly Action _flushLogs;

    private readonly MemoryUsageSink? _usageSink;

    private readonly Timer? _timer;
    private readonly Func<long> _readSelfBytes;
    private readonly Action _terminate;

    private int _busy;

    private int _checkCount;

    public MemoryWatchdog(ILogger logger, Action flushLogs, MemoryUsageSink? usageSink = null)
        : this(logger, flushLogs, usageSink, ProcessTree.SelfMemoryBytes, Terminate)
    {
        _timer = new(_ => Check(), null, CheckInterval, CheckInterval);
    }

    internal MemoryWatchdog(ILogger logger, Action flushLogs, MemoryUsageSink? usageSink,
        Func<long> readSelfBytes, Action terminate)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(flushLogs);

        _logger = logger;
        _flushLogs = flushLogs;
        _usageSink = usageSink;
        _readSelfBytes = readSelfBytes;
        _terminate = terminate;
    }

    public void Dispose()
    {
        _timer?.Dispose();
    }

    internal static MemoryUsage Measure(ILogger logger)
    {
        var sample = StartSample();
        return Measure(logger, ProcessTree.SelfMemoryBytes, ref sample);
    }

    private static MemorySample StartSample() =>
        new(DateTimeOffset.UtcNow, Environment.ProcessId, Environment.Is64BitProcess ? 64 : 32,
            null, null, null, null, MemorySampleStage.SystemCommit);

    private static MemoryUsage Measure(ILogger logger, Func<long> readSelfBytes, ref MemorySample sample)
    {
        var (availableCommit, processCount) = SystemCommitProbe.Read();
        sample = sample with
        {
            AvailableCommitBytes = availableCommit,
            SystemProcessCount = processCount,
            Stage = MemorySampleStage.OwnProcess,
        };
        var selfBytes = readSelfBytes();
        sample = sample with { PrivateBytes = selfBytes, Stage = MemorySampleStage.ProcessSnapshot };
        var parents = ProcessTree.SnapshotParentMap();
        sample = sample with { Stage = MemorySampleStage.ChildProcesses };
        var children = ProcessTree.ChildProcesses(logger, parents);
        long childBytes = 0;
        var childCount = 0;

        foreach (var child in children)
        {
            childBytes += child.Bytes;
            childCount += child.Count;
        }

        var usage = new MemoryUsage(sample.MeasuredAt,
            selfBytes,
            childBytes,
            children,
            SelfThresholdMb * BytesPerMb,
            TotalThresholdMb * BytesPerMb);
        sample = sample with
        {
            ChildProcessCount = childCount,
            Stage = availableCommit.HasValue ? MemorySampleStage.Complete : MemorySampleStage.SystemCommit,
        };
        return usage;
    }

    internal void Check()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            var sample = StartSample();
            MemoryUsage usage;
            try
            {
                usage = Measure(_logger, _readSelfBytes, ref sample);
            }
            catch (Exception exception)
            {
                _usageSink?.Record(sample);
                _logger.LogWarning(exception, "Сторож памяти пропустил замер. Следующая проверка пройдёт по расписанию");
                return;
            }

            _usageSink?.Publish(usage);
            _usageSink?.Record(sample);

            var selfBytes = usage.SelfBytes;
            var childBytes = usage.ChildBytes;
            var childCount = usage.ChildCount;
            var totalBytes = usage.TotalBytes;

            if (++_checkCount % LogEveryNthCheck == 1)
            {
                _logger.LogInformation("Память: процесс {SelfMb} МБ, дочерние {ChildMb} МБ ({ChildCount} проц.), всего {TotalMb} МБ",
                    selfBytes / BytesPerMb, childBytes / BytesPerMb, childCount, totalBytes / BytesPerMb);
            }

            if (selfBytes <= SelfThresholdMb * BytesPerMb && totalBytes <= TotalThresholdMb * BytesPerMb)
            {
                return;
            }

            _logger.LogCritical("Аномальное потребление памяти: процесс {SelfMb} МБ, дочерние {ChildMb} МБ ({ChildCount} проц.), всего {TotalMb} МБ – принудительное завершение процесса",
                selfBytes / BytesPerMb, childBytes / BytesPerMb, childCount, totalBytes / BytesPerMb);

            _flushLogs();
            _terminate();
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static void Terminate()
    {
        using var process = Process.GetCurrentProcess();
        process.Kill();
    }
}

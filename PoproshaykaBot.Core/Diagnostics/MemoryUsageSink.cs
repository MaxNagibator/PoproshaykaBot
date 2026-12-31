namespace PoproshaykaBot.Core.Diagnostics;

using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure.Persistence;
using System.Text.Json;

public sealed class MemoryUsageSink
{
    private const int SamplesPerRun = 30;

    private readonly Lock _sync = new();
    private readonly Queue<MemorySample> _current = new(SamplesPerRun);
    private readonly MemorySample[] _previous = [];
    private readonly string? _historyPath;
    private readonly ILogger? _logger;
    private bool _saveFailed;
    private MemoryUsage? _last;

    public MemoryUsageSink()
    {
    }

    internal MemoryUsageSink(string historyPath, ILogger logger)
    {
        _historyPath = historyPath;
        _logger = logger;

        try
        {
            if (File.Exists(historyPath))
            {
                _previous = JsonSerializer.Deserialize<MemorySample[]>(File.ReadAllText(historyPath)) ?? [];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(exception, "Не удалось прочитать замеры памяти прошлого запуска");
        }
    }

    public MemoryUsage? Last => Volatile.Read(ref _last);

    public MemorySample[] CaptureHistory()
    {
        lock (_sync)
        {
            return [.. _previous, .. _current];
        }
    }

    public void Publish(MemoryUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);

        Volatile.Write(ref _last, usage);
    }

    internal void Record(MemorySample sample)
    {
        lock (_sync)
        {
            if (_current.Count == SamplesPerRun)
            {
                _current.Dequeue();
            }

            _current.Enqueue(sample);
        }

        if (_historyPath is null)
        {
            return;
        }

        // The watchdog timer is the only writer. Snapshots can read while the journal is saved.
        try
        {
            AtomicFile.Save(_historyPath, JsonSerializer.Serialize(_current), keepBackup: false);
            _saveFailed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            if (!_saveFailed)
            {
                _saveFailed = true;
                _logger?.LogWarning(exception, "Не удалось сохранить историю замеров памяти");
            }
        }
    }
}

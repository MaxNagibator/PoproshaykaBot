using KeepShell.Diagnostics;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Wpf.Infrastructure.Diagnostics;

namespace PoproshaykaBot.Wpf.ViewModels.Diagnostics;

public sealed class QueueDiagnosticsCardViewModel(DiagnosticsSnapshotPublisher publisher)
    : DiagnosticsCardViewModel(publisher)
{
    private const double WarningShare = 0.8;

    private const int ErrorTextMax = 160;

    private static readonly DiagnosticsCardContent EmptyQueueContent = new(
        DiagnosticsCardState.Unknown,
        [
            new("Очередь чата", "нет данных")
            {
                Hint = "Ни очередь отправки, ни таймеры не ответили на опрос",
            },
        ]);

    private static readonly DiagnosticsCardRow[] NoChatQueueRows =
    [
        new("Очередь чата", "нет данных"),
    ];

    private readonly Dictionary<(ScheduledJob Job, Guid? RuleId), CachedJobRows> _cachedJobs = [];
    private readonly List<(ScheduledJob Job, Guid? RuleId)> _cachedJobOrder = [];
    private bool _hasCachedQueue;
    private ChatQueueStatus? _cachedQueue;
    private (int Kind, long Value) _cachedQueueSentBucket;
    private DiagnosticsCardState _cachedQueueState;
    private DiagnosticsCardRow[]? _cachedQueueRows;
    private DiagnosticsCardContent? _cachedContent;
    private IReadOnlyList<ChatDeliveryCounts>? _cachedDeliveries;

    public override string Title => "Очередь и таймеры";

    protected override DiagnosticsCardContent Build(DiagnosticsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.ChatQueue is null && snapshot.Jobs.Count == 0 && snapshot.ChatDeliveries is null)
        {
            _hasCachedQueue = false;
            _cachedQueue = null;
            _cachedQueueRows = null;
            _cachedJobs.Clear();
            _cachedJobOrder.Clear();
            _cachedContent = null;
            _cachedDeliveries = null;

            return EmptyQueueContent;
        }

        var (state, queueRows, queueChanged) = ResolveQueue(snapshot.ChatQueue, snapshot.CapturedAt);
        var deliveries = snapshot.ChatDeliveries ?? [];
        var deliveryChanged = _cachedDeliveries is null || !deliveries.SequenceEqual(_cachedDeliveries);
        _cachedDeliveries = deliveries;
        if (deliveries.Any(static item => item.Failed > 0))
        {
            state = DiagnosticsFormat.Worst(state, DiagnosticsCardState.Warning);
        }

        var jobsChanged = snapshot.Jobs.Count != _cachedJobOrder.Count;
        var hasError = false;

        for (var index = 0; index < snapshot.Jobs.Count; index++)
        {
            var job = snapshot.Jobs[index];
            if (ResolveJob(job, snapshot.CapturedAt)
                || index >= _cachedJobOrder.Count
                || _cachedJobOrder[index] != (job.Job, job.RuleId))
            {
                jobsChanged = true;
            }

            if (job.LastError is not null)
            {
                hasError = true;
            }
        }

        if (hasError)
        {
            state = DiagnosticsCardState.Error;
        }

        if (!queueChanged && !jobsChanged && !deliveryChanged && _cachedContent is { } cached && cached.State == state)
        {
            return cached;
        }

        var rows = new List<DiagnosticsCardRow>(queueRows.Length + (snapshot.Jobs.Count * 2));
        rows.AddRange(queueRows);
        AddDeliveryRows(rows, deliveries);
        _cachedJobOrder.Clear();

        foreach (var job in snapshot.Jobs)
        {
            var key = (job.Job, job.RuleId);
            _cachedJobOrder.Add(key);
            var entry = _cachedJobs[key];
            rows.Add(entry.MainRow);
            if (entry.ErrorRow is { } errorRow)
            {
                rows.Add(errorRow);
            }
        }

        if (_cachedJobs.Count > _cachedJobOrder.Count)
        {
            foreach (var key in _cachedJobs.Keys.Where(key => !_cachedJobOrder.Contains(key)).ToArray())
            {
                _cachedJobs.Remove(key);
            }
        }

        var content = new DiagnosticsCardContent(state, rows);
        _cachedContent = content;
        return content;
    }

    private (DiagnosticsCardState State, DiagnosticsCardRow[] Rows, bool Changed) ResolveQueue(ChatQueueStatus? queueStatus, DateTimeOffset now)
    {
        var sentBucket = queueStatus is not null
            ? DiagnosticsFormat.GetAgoBucket(queueStatus.LastSentAt, now)
            : (0, 0L);

        if (_hasCachedQueue
            && _cachedQueueRows is not null
            && Equals(_cachedQueue, queueStatus)
            && _cachedQueueSentBucket == sentBucket)
        {
            return (_cachedQueueState, _cachedQueueRows, false);
        }

        DiagnosticsCardState state;
        DiagnosticsCardRow[] rows;

        if (queueStatus is not { } queue)
        {
            state = DiagnosticsCardState.Unknown;
            rows = NoChatQueueRows;
        }
        else
        {
            var share = DiagnosticsFormat.Share(queue.Length, queue.Capacity);
            rows =
            [
                new("Очередь Twitch", $"{DiagnosticsFormat.Number(queue.Length)} из {DiagnosticsFormat.Number(queue.Capacity)}")
                {
                    Hint = share is { } value
                        ? $"{DiagnosticsFormat.Percent(value)} ёмкости; на полной очереди отправка ждёт места"
                        : "Ёмкость очереди неизвестна",
                    Fill = share,
                },
                new("Отправка Twitch", DiagnosticsFormat.Ago(queue.LastSentAt, now))
                {
                    Hint = DiagnosticsFormat.Moment(queue.LastSentAt),
                },
            ];

            state = share >= WarningShare
                ? DiagnosticsCardState.Warning
                : DiagnosticsCardState.Ok;
        }

        _hasCachedQueue = true;
        _cachedQueue = queueStatus;
        _cachedQueueSentBucket = sentBucket;
        _cachedQueueState = state;
        _cachedQueueRows = rows;

        return (state, rows, true);
    }

    private static void AddDeliveryRows(List<DiagnosticsCardRow> rows, IReadOnlyList<ChatDeliveryCounts> deliveries)
    {
        if (deliveries.Count == 0)
        {
            rows.Add(new("Отправки по площадкам", "нет данных"));
            return;
        }

        var platforms = deliveries.Select(static delivery => delivery.Platform.ToString()).ToArray();
        rows.Add(new("Отправки", string.Empty)
        {
            IsHeader = true,
            Columns = platforms,
        });
        AddRow("Пропущено до очереди", static delivery => delivery.SkippedBeforeQueue);
        AddRow("Принято в очередь", static delivery => delivery.Accepted);
        AddRow("Отправлено", static delivery => delivery.Sent);
        AddRow("Ошибок после приёма", static delivery => delivery.Failed);

        void AddRow(string label, Func<ChatDeliveryCounts, long> count)
        {
            var columns = deliveries.Select(delivery => DiagnosticsFormat.Number(count(delivery))).ToArray();
            rows.Add(new(label, string.Empty)
            {
                Columns = columns,
                Hint = string.Join(", ", platforms.Zip(columns, static (platform, value) => $"{platform}: {value}")),
            });
        }
    }

    private bool ResolveJob(ScheduledJobStatus job, DateTimeOffset now)
    {
        var untilBucket = DiagnosticsFormat.GetUntilBucket(job.NextRunAt, now);
        var agoBucket = DiagnosticsFormat.GetAgoBucket(job.LastRunAt, now);

        var key = (job.Job, job.RuleId);
        var name = job.Title ?? Describe(job.Job);
        if (_cachedJobs.TryGetValue(key, out var cached)
            && cached.NextRunAt == job.NextRunAt
            && cached.Interval == job.Interval
            && cached.LastRunAt == job.LastRunAt
            && cached.AgoBucket == agoBucket
            && cached.UntilBucket == untilBucket
            && string.Equals(cached.Name, name, StringComparison.Ordinal)
            && string.Equals(cached.Delivery, job.Delivery, StringComparison.Ordinal)
            && string.Equals(cached.LastError, job.LastError, StringComparison.Ordinal))
        {
            return false;
        }

        var scheduleHint = cached is not null
            && cached.NextRunAt == job.NextRunAt
            && cached.Interval == job.Interval
            && cached.LastRunAt == job.LastRunAt
            && cached.AgoBucket == agoBucket
            && string.Equals(cached.Delivery, job.Delivery, StringComparison.Ordinal)
            ? cached.ScheduleHint
            : Schedule(job, now);

        var mainRow = cached is not null
            && cached.NextRunAt == job.NextRunAt
            && cached.UntilBucket == untilBucket
            && string.Equals(cached.Name, name, StringComparison.Ordinal)
            && ReferenceEquals(cached.ScheduleHint, scheduleHint)
            ? cached.MainRow
            : new DiagnosticsCardRow(name, ScheduleValue(job, now))
            {
                Hint = scheduleHint,
            };

        DiagnosticsCardRow? errorRow;
        if (job.LastError is not { } error)
        {
            errorRow = null;
        }
        else if (cached?.ErrorRow is not null && string.Equals(cached.Name, name, StringComparison.Ordinal)
            && string.Equals(cached.LastError, error, StringComparison.Ordinal))
        {
            errorRow = cached.ErrorRow;
        }
        else
        {
            errorRow = new($"{name}: ошибка", Shorten(error))
            {
                Hint = error,
            };
        }

        _cachedJobs[key] = new(
            job.NextRunAt,
            job.Interval,
            job.LastRunAt,
            job.LastError,
            name,
            job.Delivery,
            untilBucket,
            agoBucket,
            scheduleHint,
            mainRow,
            errorRow);

        return true;
    }

    private static string ScheduleValue(ScheduledJobStatus job, DateTimeOffset now)
    {
        var value = DiagnosticsFormat.Until(job.NextRunAt, now);
        if (job.RuleId is null || job.Interval is not { } interval)
        {
            return value;
        }

        var state = job.NextRunAt is null ? "стоп" : value;
        return $"{DiagnosticsFormat.Duration(interval)} · {state}";
    }

    private static string Schedule(ScheduledJobStatus job, DateTimeOffset now)
    {
        var lastRun = $"последний запуск {DiagnosticsFormat.Ago(job.LastRunAt, now)}";
        if (job.Delivery is { } delivery) lastRun = $"{lastRun}. {delivery}";

        return (job.NextRunAt, job.Interval) switch
        {
            (not null, { } interval) => $"в {DiagnosticsFormat.Moment(job.NextRunAt)}, интервал {DiagnosticsFormat.Duration(interval)}, {lastRun}",
            (not null, null) => $"в {DiagnosticsFormat.Moment(job.NextRunAt)}, {lastRun}",
            (null, { } interval) => $"интервал {DiagnosticsFormat.Duration(interval)}, {lastRun}",
            _ => lastRun,
        };
    }

    private sealed record CachedJobRows(
        DateTimeOffset? NextRunAt,
        TimeSpan? Interval,
        DateTimeOffset? LastRunAt,
        string? LastError,
        string Name,
        string? Delivery,
        (int Kind, long Value) UntilBucket,
        (int Kind, long Value) AgoBucket,
        string ScheduleHint,
        DiagnosticsCardRow MainRow,
        DiagnosticsCardRow? ErrorRow);

    private static string Shorten(string error)
    {
        var text = error.ReplaceLineEndings(" ").Trim();

        return text.Length <= ErrorTextMax ? text : text[..ErrorTextMax] + "…";
    }

    private static string Describe(ScheduledJob job)
    {
        return job switch
        {
            ScheduledJob.Broadcast => "Следующая рассылка",
            ScheduledJob.StatisticsAutoSave => "Следующее автосохранение",
            _ => "Работа по расписанию",
        };
    }
}

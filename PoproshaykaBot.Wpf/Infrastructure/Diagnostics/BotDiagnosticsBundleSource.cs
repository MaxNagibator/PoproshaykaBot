using KeepShell.Bootstrap;
using KeepShell.Diagnostics;
using KeepShell.Updates;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Runtime;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Wpf.Bootstrap;
using System.Globalization;
using System.Text;

namespace PoproshaykaBot.Wpf.Infrastructure.Diagnostics;

public sealed class BotDiagnosticsBundleSource(
    IEnumerable<ISettingsSnapshotContributor> snapshotContributors,
    DiagnosticsSnapshotSource snapshots,
    ILogger<BotDiagnosticsBundleSource> logger,
    PreviousRunState? previousRun = null,
    UnobservedTaskExceptionTracker? unobservedExceptions = null,
    BindingErrorSink? bindingErrors = null,
    IUpdateEnvironment? updateEnvironment = null,
    UserStatisticsLoader? userStatisticsLoader = null,
    UserStatisticsRepository? userStatisticsRepository = null,
    BroadcastHistoryStore? broadcastHistoryStore = null,
    ActiveBroadcastStore? activeBroadcastStore = null,
    PollHistoryStore? pollHistoryStore = null,
    Func<string?>? webView2VersionProvider = null,
    Func<IReadOnlyList<DisplayMonitorInfo>>? displayMonitorProvider = null,
    RunStateStore? runStateStore = null,
    UpdateAttemptJournal? updateAttempts = null,
    KeepShellLoggingOptions? logging = null,
    BotDiagnosticsPrivacySource? privacy = null) : IDiagnosticsBundleSource
{
    private const int MaxBindingErrorLines = 30;
    private const int MaxBindingMessageLength = 240;
    private const int MaxRecentBroadcastLines = 8;
    private const int MaxIncidentLogEvents = 20;

    private readonly Func<string?> _webView2VersionProvider = webView2VersionProvider ?? TryReadWebView2Version;
    private readonly Func<IReadOnlyList<DisplayMonitorInfo>> _displayMonitorProvider = displayMonitorProvider ?? DisplayMonitorProbe.Capture;

    public IEnumerable<DiagnosticsEntry> Collect()
    {
        yield return Build("settings.txt", BuildSettings);
        yield return Build("bot-snapshot.txt", BuildSnapshot);
        yield return BuildLaunchHistory();
        var attempt = updateAttempts?.ReadDiagnostic() ?? default;
        yield return new DiagnosticsEntry("update-attempt.json", attempt.Text ?? string.Empty)
        {
            Status = attempt.ReadError ? DiagnosticsSourceStatus.ReadError
                : attempt.Text is null ? DiagnosticsSourceStatus.Missing : DiagnosticsSourceStatus.Collected,
            FirstTimestamp = attempt.Timestamp,
            LastTimestamp = attempt.Timestamp,
        };
    }

    public DiagnosticsIncident? CollectIncident()
    {
        var previousFailure = previousRun is { WasUnclean: true, Record: { } record }
            && record.ExitReason is null or AppExitReason.Failed ? record : null;
        var history = runStateStore?.ReadLaunchHistory(logger) ?? [];
        var failure = history
            .Where(item => item.Status is not (RunStateStatus.None or RunStateStatus.Running)
                || item.ExitReason == AppExitReason.Failed)
            .Append(previousFailure)
            .OfType<RunStateRecord>()
            .MaxBy(item => item.StartedAtUtc);
        if (failure is null)
        {
            return null;
        }

        var events = new List<string>();
        if (logging is not null)
        {
            // Строки журнала без метки запуска пишет сборка старше этой; к аварии их привязывает только время –
            // от старта аварийного запуска до старта следующего. Единственный экземпляр бота не даёт
            // двум запускам писать в журнал одновременно.
            var nextStart = history.Select(item => item.StartedAtUtc).Where(start => start > failure.StartedAtUtc)
                .Order().Cast<DateTimeOffset?>().FirstOrDefault();
            events.AddRange(BotDiagnosticLog.Read(logging, logger)
                .Where(entry => entry.RunId is { } id
                    ? id == failure.RunId
                    : entry.Timestamp is { } at && at >= failure.StartedAtUtc && (nextStart is null || at < nextStart))
                .TakeLast(MaxIncidentLogEvents)
                .Select(entry => entry.Timestamp is { } timestamp ? $"{timestamp:O} | {entry.Line}" : entry.Line));
        }

        if (failure.RunId is { } runId
            && updateAttempts?.ReadDiagnostic() is { RunId: var attemptRunId, Text: { } attempt }
            && attemptRunId == runId)
        {
            events.Add(attempt);
        }

        var cause = failure.Status == RunStateStatus.Running && failure.ExitReason is null
            ? "запуск прервался, последнее состояние записано до завершения работы"
            : Exit(failure);
        if (failure.ExceptionType is { } exceptionType)
        {
            cause += $". {exceptionType}";
        }

        return new($"Аварийный запуск {failure.RunId?.ToString("N") ?? DiagnosticsFormat.Unset}, "
            + $"PID {failure.ProcessId}, {failure.StartedAtUtc:O}, версия {failure.Version}", cause, events);
    }

    public DiagnosticsPrivacyFacts CollectPrivacy() => privacy?.Collect(logger) ?? DiagnosticsPrivacyFacts.Empty;

    private DiagnosticsEntry BuildLaunchHistory()
    {
        const string name = "launch-history.txt";
        var unreadable = 0;
        var records = runStateStore?.ReadLaunchHistory(out unreadable, logger) ?? [];
        var builder = new StringBuilder();
        foreach (var record in records)
        {
            var launch = record.Launch!;
            builder.AppendLine($"{record.StartedAtUtc:O} | {launch.ExecutableName ?? DiagnosticsFormat.Unset} | "
                + $"версия {record.Version} | коммит {record.Commit ?? DiagnosticsFormat.Unset} | процесс {launch.Architecture} | "
                + $"профиль {launch.ProfileId} | запуск после обновления: {YesNo(launch.AfterUpdate)} | {Exit(record)}"
                + $" | запуск {record.RunId?.ToString("N") ?? DiagnosticsFormat.Unset}");
        }

        return new(name, builder.ToString())
        {
            Status = records.Count == 0
                ? (unreadable == 0 ? DiagnosticsSourceStatus.Missing : DiagnosticsSourceStatus.ReadError)
                : (unreadable == 0 ? DiagnosticsSourceStatus.Collected : DiagnosticsSourceStatus.Truncated),
            FirstLine = 1,
            FirstTimestamp = records.Count == 0 ? null : records[0].StartedAtUtc,
            LastTimestamp = records.Count == 0 ? null : records[^1].StartedAtUtc,
        };
    }

    private static string Exit(RunStateRecord record) => record.Status switch
    {
        RunStateStatus.MemoryWatchdog => "превышен предел памяти",
        RunStateStatus.ShutdownWatchdog => "превышено время завершения работы",
        RunStateStatus.StartupFailed => "ошибка запуска",
        RunStateStatus.StopFailed => "ошибка завершения работы",
        RunStateStatus.FatalShutdown => "непредвиденная ошибка",
        _ => record.ExitReason switch
        {
            AppExitReason.Normal => "штатное завершение",
            AppExitReason.AlreadyRunning => "другая копия уже запущена",
            AppExitReason.Failed => "ошибка приложения",
            AppExitReason.UpdatePending => "перезапуск для обновления",
            AppExitReason.Restart or AppExitReason.ForcedRestart => "перезапуск по команде пользователя",
            _ => "причина завершения не записана",
        },
    };

    private static void Append(StringBuilder builder, string store, string description)
    {
        builder.Append(store).Append(": ").AppendLine(description);
    }

    private static string Moment(DateTimeOffset? value)
    {
        return value is { } moment
            ? moment.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", UiCulture.Russian)
            : DiagnosticsFormat.Unset;
    }

    private static string YesNo(bool value) => value ? "да" : "нет";

    private static string Truncate(string value, int maxLength)
    {
        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "…";
    }

    private static string? TryReadWebView2Version()
    {
        try
        {
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private DiagnosticsEntry Build(string name, Func<string> build)
    {
        try
        {
            var text = build();

            return new DiagnosticsEntry(name, text);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Запись {Entry} в пакет диагностики не собралась", name);

            return new DiagnosticsEntry(name, string.Empty) { Status = DiagnosticsSourceStatus.ReadError };
        }
    }

    private string BuildSettings()
    {
        var builder = new StringBuilder();

        foreach (var contributor in snapshotContributors)
        {
            foreach (var entry in contributor.CollectSnapshots())
            {
                Append(builder, entry.Key, entry.Description);
            }
        }

        return builder.ToString();
    }

    private void AppendRuntimeEnvironment(StringBuilder builder)
    {
        var stamp = AppBuildBadge.StartupLine ?? "нет build-stamp";
        var updateKind = updateEnvironment?.Kind.ToString() ?? DiagnosticsFormat.Unset;
        var storageMode = AppPaths.IsBaseDirectoryOverridden
            ? "override"
            : AppPaths.IsPortable ? "portable" : "AppData";

        builder.AppendLine($"Сборка: версия {AppInfo.Version}, отметка {stamp}, обновления {updateKind}, хранение {storageMode}");

        AppendPreviousRun(builder);

        var webView2Version = _webView2VersionProvider();
        builder.AppendLine($"WebView2 Runtime: {webView2Version ?? "недоступен"}");

        var monitors = _displayMonitorProvider();
        builder.AppendLine($"Мониторы: {monitors.Count}");

        foreach (var monitor in monitors)
        {
            var primary = monitor.IsPrimary ? ", основной" : string.Empty;
            var dpiText = monitor.DpiX is { } dpiX && monitor.DpiY is { } dpiY
                ? $"DPI {dpiX}x{dpiY} ({(int)Math.Round(dpiX / 96.0 * 100.0)} %)"
                : "DPI недоступен";
            builder.AppendLine(
                $"  монитор {monitor.Index}{primary}: {monitor.Left},{monitor.Top} {monitor.Width}x{monitor.Height}, {dpiText}");
        }
    }

    private void AppendPreviousRun(StringBuilder builder)
    {
        if (previousRun is not { WasUnclean: true })
        {
            builder.AppendLine("Прошлый запуск: штатно");
            return;
        }

        if (previousRun.Record is not { } record)
        {
            builder.AppendLine("Прошлый запуск: нештатно (файл маркера не прочитан)");
            return;
        }

        builder.AppendLine(
            $"Прошлый запуск: нештатно (статус {record.Status}, PID {record.ProcessId}, старт {Moment(record.StartedAtUtc)}, "
            + $"обновление {Moment(record.UpdatedAtUtc)}, версия {record.Version}, коммит {record.Commit ?? DiagnosticsFormat.Unset}, "
            + $"сбой {record.ExceptionType ?? DiagnosticsFormat.Unset})");
    }

    private void AppendErrorSensors(StringBuilder builder)
    {
        if (bindingErrors is not null)
        {
            var records = bindingErrors.Records;
            builder.AppendLine($"Ошибки привязки WPF: всего {bindingErrors.Count}, в буфере {records.Count}");

            foreach (var record in records.TakeLast(MaxBindingErrorLines))
            {
                var scope = string.IsNullOrWhiteSpace(record.Case) ? string.Empty : $"[{record.Case}/{record.Theme}] ";
                builder.AppendLine($"  привязка: {scope}{Truncate(record.Message, MaxBindingMessageLength)}");
            }
        }

        if (unobservedExceptions is not null)
        {
            var snapshot = unobservedExceptions.Capture();
            builder.AppendLine($"Необработанные фоновые задачи: сбоев {snapshot.FailureCount}, отмен {snapshot.CanceledCount}");

            foreach (var failure in snapshot.RecentFailures)
            {
                var frame = string.IsNullOrWhiteSpace(failure.TopFrame) ? string.Empty : $" @ {failure.TopFrame}";
                builder.AppendLine($"  задача {Moment(failure.ObservedAtUtc)}: {failure.ExceptionType}{frame}");
            }
        }
    }

    private void AppendStorageHealth(StringBuilder builder)
    {
        if (userStatisticsLoader is not null)
        {
            var state = userStatisticsLoader.LoadState;
            if (state == StatisticsLoadState.Loaded && userStatisticsRepository is not null)
            {
                var (accounts, channelCounters, unattributedCounters, linkGroups) = userStatisticsRepository.GetCatalogCounts();
                builder.AppendLine(
                    $"Статистика пользователей: состояние {state}, аккаунтов {accounts}, канальных {channelCounters}, "
                    + $"без канала {unattributedCounters}, связей {linkGroups}");
            }
            else
            {
                builder.AppendLine($"Статистика пользователей: состояние {state}");
            }
        }

        if (broadcastHistoryStore is not null)
        {
            var summary = broadcastHistoryStore.CaptureDiagnosticsSummary(MaxRecentBroadcastLines);
            builder.AppendLine(
                $"История эфиров: источник {summary.SourceReadState}, проекция {summary.ProjectionReadState}, "
                + $"запись {YesNo(summary.CanWriteSource)}/{YesNo(summary.CanWriteProjection)}, "
                + $"проекция отстаёт {YesNo(summary.ProjectionOutOfDate)}, ожидает записи {YesNo(summary.HasPendingFlush)}, "
                + $"всего {summary.TotalCount}");

            foreach (var item in summary.Recent)
            {
                var platforms = item.Platforms.Count == 0
                    ? DiagnosticsFormat.Unset
                    : string.Join('+', item.Platforms);
                var tracked = item.TrackedDuration is { } duration
                    ? FormatDuration(duration)
                    : DiagnosticsFormat.Unset;
                var shortId = item.Id.ToString("N", CultureInfo.InvariantCulture)[..8];

                builder.AppendLine(
                    $"  эфир {shortId}: площадки {platforms}, канал {item.PrimaryChannelId ?? DiagnosticsFormat.Unset}, "
                    + $"{Moment(item.StartedAt)}..{Moment(item.EndedAt)}, сегментов {item.SegmentCount} ({FormatDuration(item.SegmentsTotalDuration)}), "
                    + $"учтено {tracked}, скрыт {YesNo(item.IsHidden)}");

                foreach (var observation in item.Observations)
                {
                    if (observation.Intervals is not { Count: > 0 } intervals)
                    {
                        builder.AppendLine($"    {observation.Platform}: "
                            + (observation.Intervals is null ? "данных об интервалах нет" : "интервалов наблюдения нет"));
                        continue;
                    }

                    foreach (var interval in intervals)
                    {
                        builder.AppendLine($"    {observation.Platform}: {Moment(interval.StartedAt)}..{Moment(interval.EndedAt)}, "
                            + $"начало: {DescribeBoundary(interval.OpenReason)}, конец: {DescribeBoundary(interval.CloseReason)}");
                    }
                }
            }
        }

        if (activeBroadcastStore is not null)
        {
            var active = activeBroadcastStore.CaptureDiagnosticsSummary();
            if (!active.HasDraft)
            {
                builder.AppendLine($"Активный черновик эфира: чтение {active.ReadState}, запись {YesNo(active.CanWrite)}, черновика нет");
            }
            else
            {
                var platforms = active.Platforms.Count == 0
                    ? DiagnosticsFormat.Unset
                    : string.Join(", ", active.Platforms.Select(static p =>
                        $"{p.Platform}({p.ChannelId ?? DiagnosticsFormat.Unset}/{p.StreamId ?? DiagnosticsFormat.Unset})"));
                var shortId = active.BroadcastId?.ToString("N", CultureInfo.InvariantCulture)[..8] ?? DiagnosticsFormat.Unset;

                builder.AppendLine(
                    $"Активный черновик эфира: чтение {active.ReadState}, запись {YesNo(active.CanWrite)}, "
                    + $"id {shortId}, старт {Moment(active.StartedAt)}, обновлён {Moment(active.UpdatedAt)}, "
                    + $"завершён {Moment(active.EndedAt)}, площадки {platforms}");
            }
        }

        if (pollHistoryStore is not null)
        {
            var polls = pollHistoryStore.CaptureDiagnosticsSummary();
            builder.AppendLine(
                $"История голосований: чтение {polls.ReadState}, запись {YesNo(polls.CanPersist)}, "
                + $"несохранённых {YesNo(polls.HasUnsavedChanges)}, "
                + $"записей {polls.EntryCount}");
        }
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return duration < TimeSpan.Zero
            ? "00:00:00"
            : string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}");
    }

    private static void AppendMemory(StringBuilder builder, MemoryUsage? usage)
    {
        if (usage is not { } memory)
        {
            builder.AppendLine("Память: данных нет");

            return;
        }

        builder.AppendLine($"Память: приложение {memory.SelfBytes} B из {memory.SelfThresholdBytes} B, "
            + $"дочерние {memory.ChildBytes} B в {memory.ChildCount} проц. из {memory.TotalThresholdBytes} B, замер {Moment(memory.MeasuredAt)}");

        foreach (var child in memory.Children)
        {
            builder.AppendLine($"  процесс {child.Name}: {child.Bytes} B, {child.Count} шт.");
        }
    }

    private static string DescribeBoundary(ObservationBoundary reason) => reason switch
    {
        ObservationBoundary.ChatSubscribed => "подписка на чат установлена",
        ObservationBoundary.ChatAlreadySubscribed => "подписка на чат уже действовала",
        ObservationBoundary.ChatSubscriptionEnded => "чтение чата прервано или остановлено",
        ObservationBoundary.PlatformEnded => "площадка завершила эфир",
        ObservationBoundary.ChannelChanged => "сменился канал или эфир",
        ObservationBoundary.LastCheckpoint => "последнее сохранённое состояние",
        ObservationBoundary.BroadcastEnded => "эфир завершён",
        ObservationBoundary.SessionBoundary => "граница эфира на площадке",
        _ => "причина не записана",
    };

    private static void AppendConnections(StringBuilder builder, DiagnosticsSnapshot snapshot)
    {
        foreach (var session in snapshot.EventSub)
        {
            builder.AppendLine($"EventSub {session.Role}: {session.State}, последний keepalive {Moment(session.LastKeepaliveAt)}, "
                + $"последнее прикладное событие {Moment(session.LastNotificationAt)}, "
                + $"попытка {session.ReconnectAttempt} из {session.ReconnectLimit}");
        }

        builder.AppendLine(snapshot.Chat is { } chat
            ? $"Чат Twitch: {chat.State}, канал {chat.Channel ?? DiagnosticsFormat.Unset}, вход {Moment(chat.JoinedAt)}, "
                + $"последнее сообщение {Moment(chat.LastMessageAt)}, начало разрыва {Moment(chat.LastGapStartedAt)}, "
                + $"подписка восстановлена {Moment(chat.LastSubscriptionRestoredAt)}"
            : "Чат Twitch: данных нет");

        builder.AppendLine(snapshot.Obs is { } obs
            ? $"OBS: {obs.State}, последнее событие {Moment(obs.LastEventAt)}, "
                + $"последнее подключение {Moment(obs.Attempts?.LastConnectedAt)}, "
                + $"отказ подключения: {DiagnosticsFormat.Describe(obs.Attempts?.Failure)}, "
                + $"повторов после отказа: {obs.Attempts?.RetryCount.ToString(CultureInfo.InvariantCulture) ?? DiagnosticsFormat.Unset}"
            : "OBS: данных нет");

        if (snapshot.Sse is { } sse)
        {
            var running = sse.Running ? "работает" : "остановлен";

            builder.AppendLine($"Веб-сервер: {running}, клиентов {sse.ClientCount}, потери в общей очереди {sse.DroppedMessageCount}, потери в очередях клиентов {sse.ClientDroppedMessageCount}");
        }
        else
        {
            builder.AppendLine("Веб-сервер: данных нет");
        }

        AppendYouTubeSection(builder, snapshot);
    }

    private static void AppendYouTubeSection(StringBuilder builder, DiagnosticsSnapshot snapshot)
    {
        if (snapshot.YouTubeMonitoring is { } ytMonitor)
        {
            var streamText = !ytMonitor.Enabled
                ? "отключён"
                : ytMonitor.StreamStatus switch
                {
                    StreamStatus.Online => "онлайн",
                    StreamStatus.Offline => "офлайн",
                    _ => "неизвестно",
                };

            var issueText = ytMonitor.Issue switch
            {
                YouTubeMonitorIssue.MissingBroadcasterAuth => "нужна авторизация ведущего",
                YouTubeMonitorIssue.MissingBotAuth => "нужна авторизация бота",
                YouTubeMonitorIssue.InvalidTargetChannel => "целевой канал не найден",
                YouTubeMonitorIssue.MultipleActiveBroadcasts => $"несколько активных трансляций ({ytMonitor.ActiveCandidateCount})",
                YouTubeMonitorIssue.QuotaExhausted => "квота исчерпана",
                YouTubeMonitorIssue.TransientError => $"ошибка опроса (сбоев: {ytMonitor.ConsecutiveFailures})",
                YouTubeMonitorIssue.AccessUnverified => "доступ аккаунта не подтверждён",
                _ => "без замечаний",
            };

            var transportText = ytMonitor.Transport switch
            {
                YouTubeMonitoringTransport.InnerTubeDiscovery => "InnerTube",
                YouTubeMonitoringTransport.HybridInnerTubeAndDataApi => "InnerTube + Data API",
                YouTubeMonitoringTransport.DataApi => "Data API",
                _ => "нет",
            };

            builder.AppendLine(
                $"Мониторинг YouTube: {streamText}, канал {ytMonitor.TargetChannelId ?? DiagnosticsFormat.Unset}, "
                + $"видео {ytMonitor.ActiveVideoId ?? DiagnosticsFormat.Unset}, чат {ytMonitor.ActiveLiveChatId ?? DiagnosticsFormat.Unset}, "
                + $"состояние: {issueText}, последний опрос {Moment(ytMonitor.LastPollAt)}, транспорт {transportText}");
            builder.AppendLine($"  С запуска приложения: зрители из ответа поиска {ytMonitor.ReusedViewerSamples}, "
                + $"совмещённые обновления {ytMonitor.JoinedRefreshes}, сигналы запуска OBS для поиска эфира {ytMonitor.ObsDiscoveryRequests}");
            builder.AppendLine($"  Фоновые видео с запуска приложения – успешных групповых запросов {ytMonitor.BatchedVideoRequests}, видео в них {ytMonitor.BatchedVideoIds}");
            builder.AppendLine($"  Ответов мониторинга с паузой Retry-After с запуска приложения – {ytMonitor.RetryAfterResponses}");
        }
        else
        {
            builder.AppendLine("Мониторинг YouTube: данных нет");
        }

        if (snapshot.YouTubeChat is { } ytChat)
        {
            var transportText = ytChat.Transport switch
            {
                YouTubeChatTransport.GrpcStream => "gRPC",
                YouTubeChatTransport.HttpStream => "поток HTTP",
                YouTubeChatTransport.RestPolling => "REST",
                YouTubeChatTransport.InnerTube => "InnerTube",
                _ => "нет",
            };

            var issueSuffix = ytChat.Issue switch
            {
                ChatReadIssue.MissingBotAuth => ", нужна авторизация бота",
                ChatReadIssue.WaitingForActiveBroadcast => ", ожидание активной трансляции",
                ChatReadIssue.ChatDisabled => ", чат отключён на трансляции",
                ChatReadIssue.QuotaExhausted => ", квота исчерпана",
                ChatReadIssue.TransientError => ", ошибка чтения",
                _ => string.Empty,
            };

            builder.AppendLine(
                $"Чат YouTube: {DiagnosticsFormat.Describe(ytChat.State)} ({transportText}{issueSuffix}), "
                + $"канал {ytChat.Channel ?? DiagnosticsFormat.Unset}, чат {ytChat.LiveChatId ?? DiagnosticsFormat.Unset}, "
                + $"сообщений {DiagnosticsFormat.Number(ytChat.ReceivedMessages)}, разрывов курсора {ytChat.GapCount}, "
                + $"последнее сообщение {Moment(ytChat.LastMessageAt)}, начало разрыва {Moment(ytChat.LastGapStartedAt)}, "
                + $"чат восстановлен {Moment(ytChat.LastSubscriptionRestoredAt)}");
            if (ytChat.TransportTime is { } durations && ytChat.TransportReasons is { } reasons)
            {
                builder.AppendLine($"  Чтение с запуска приложения, последний выбор транспорта {Moment(ytChat.LastTransportChangeUtc)}");
                builder.AppendLine($"  Увеличенные паузы без новых событий чата с запуска приложения – gRPC {ytChat.IdleGrpcDelays}, REST {ytChat.IdleRestDelays}, поток HTTP {ytChat.IdleHttpStreamDelays}");
                builder.AppendLine($"  Сигналы закрытия или недоступности чата – {ytChat.EndedChatSignals}, запросы обновления эфира по ним – {ytChat.EndedChatRefreshes}");
                if (ytChat.PollingInterval is { } interval)
                {
                    builder.AppendLine($"  Интервал чтения чата {interval:c}");
                }
                foreach (var (transport, elapsed) in durations.OrderBy(static pair => pair.Key))
                {
                    builder.AppendLine($"    {transport} – {elapsed:c}");
                }
                foreach (var (reason, count) in reasons.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                {
                    builder.AppendLine($"    {reason} – {count}");
                }
            }
        }
        else
        {
            builder.AppendLine("Чат YouTube: данных нет");
        }

        if (snapshot.YouTubeQuota is { } ytQuota)
        {
            var markers = new List<string>(3);

            if (ytQuota.ExhaustedByServer)
            {
                markers.Add("исчерпана по ответу сервера");
            }

            if (ytQuota.Reliability == YouTubeQuotaReliability.CorruptFile)
            {
                markers.Add("файл quota.json повреждён");
            }

            if (!ytQuota.CanWriteFile)
            {
                markers.Add("запись заморожена до перезапуска");
            }

            var markerSuffix = markers.Count > 0 ? $", {string.Join(", ", markers)}" : string.Empty;

            static string Usage(DateOnly day, DateTimeOffset? changed, int total, IReadOnlyDictionary<YouTubeQuotaCategory, int>? categories)
            {
                var details = categories?.OrderBy(static kv => kv.Key).Select(static kv => $"{kv.Key}={kv.Value}").ToList() ?? [];
                var remaining = total - (categories?.Values.Sum() ?? 0);
                if (remaining > 0)
                {
                    details.Add($"без категории={remaining}");
                }

                var timestamp = changed?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? DiagnosticsFormat.Unset;
                var summary = details.Count > 0 ? ", категории: " + string.Join(", ", details) : string.Empty;
                return $"локальная оценка за {day:yyyy-MM-dd} PT, последнее изменение UTC: {timestamp}{summary}";
            }

            builder.AppendLine(
                $"Квота YouTube ({ytQuota.ProjectKey ?? DiagnosticsFormat.Unset}): "
                + $"{DiagnosticsFormat.Number(ytQuota.CommittedUnits)} из {DiagnosticsFormat.Number(ytQuota.DailyBudget)} "
                + $"(в резерве {DiagnosticsFormat.Number(ytQuota.ReservedUnits)}, "
                + $"бот {DiagnosticsFormat.Number(ytQuota.BotCommittedUnits)}, "
                + $"ведущий {DiagnosticsFormat.Number(ytQuota.BroadcasterCommittedUnits)}, "
                + $"сброс {Moment(ytQuota.NextResetAt)}{markerSuffix})");
            void AppendMethods(int total, IReadOnlyDictionary<string, YouTubeMethodUsage>? methods)
            {
                if (methods is not null)
                {
                    foreach (var (method, usage) in methods.OrderByDescending(static pair => pair.Value.Units).ThenBy(static pair => pair.Key, StringComparer.Ordinal))
                    {
                        builder.AppendLine($"    {method} – вызовов {usage.Calls}, единиц {usage.Units}");
                        if (usage.MinimumCostCalls > 0)
                        {
                            builder.AppendLine($"      Из них отказов по авторизации или квоте – {usage.MinimumCostCalls} (оценка по 1 единице)");
                        }
                        total -= usage.Units;
                    }
                }

                if (total > 0)
                {
                    builder.AppendLine($"    Без разбивки по методам – единиц {total}");
                }
            }

            builder.AppendLine("  " + Usage(ytQuota.PacificDate, ytQuota.LastChangeUtc, ytQuota.CommittedUnits, ytQuota.CategoryUnits));
            AppendMethods(ytQuota.CommittedUnits, ytQuota.Methods);
            builder.AppendLine($"  Предотвращено повторных действий в чате с запуска приложения: {ytQuota.DuplicateWrites}");
            builder.AppendLine($"  Отправка с запуска приложения – ответов с паузой Retry-After {ytQuota.SendRetryAfterResponses}, сообщений со сроком короче паузы {ytQuota.SendsExpiringBeforeRetry}");
            if (ytQuota.PreviousDay is { } previous)
            {
                builder.AppendLine("  Предыдущие сутки: " + Usage(previous.PacificDate, previous.LastChangeUtc, previous.CommittedUnits, previous.CategoryUnits)
                    + $", всего {previous.CommittedUnits} из {previous.DailyBudget}, бот {previous.BotCommittedUnits}, ведущий {previous.BroadcasterCommittedUnits}, "
                    + $"исчерпание по ответу сервера: {YesNo(previous.ExhaustedByServer)}");
                AppendMethods(previous.CommittedUnits, previous.Methods);
            }
            else
            {
                builder.AppendLine("  Предыдущие сутки: данных нет");
            }
        }
        else
        {
            builder.AppendLine("Квота YouTube: данных нет");
        }
    }

    private static void AppendQueueAndJobs(StringBuilder builder, DiagnosticsSnapshot snapshot)
    {
        builder.AppendLine(snapshot.ChatQueue is { } queue
            ? $"Очередь Twitch: {queue.Length} из {queue.Capacity}, последняя отправка {Moment(queue.LastSentAt)}"
            : "Очередь Twitch: данных нет");

        if (snapshot.ChatDeliveries is { Count: > 0 } deliveries)
        {
            foreach (var delivery in deliveries)
            {
                builder.AppendLine($"Отправки {delivery.Platform}: пропущено до очереди {delivery.SkippedBeforeQueue}, "
                    + $"принято {delivery.Accepted}, отправлено {delivery.Sent}, ошибок после приёма {delivery.Failed}");
            }
        }
        else
        {
            builder.AppendLine("Отправки по площадкам: данных нет");
        }

        foreach (var job in snapshot.Jobs)
        {
            builder.AppendLine($"Работа {job.Job}: интервал {job.Interval?.ToString() ?? DiagnosticsFormat.Unset}, "
                + $"следующий запуск {Moment(job.NextRunAt)}, последний {Moment(job.LastRunAt)}, ошибка {job.LastError ?? DiagnosticsFormat.Unset}");
        }
    }

    private static void AppendMemoryHistory(StringBuilder builder, IReadOnlyList<MemorySample>? history)
    {
        if (history is not { Count: > 0 })
        {
            return;
        }

        static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? DiagnosticsFormat.Unset;

        builder.AppendLine("Последние замеры памяти (время UTC, байты):");
        foreach (var sample in history)
        {
            var stage = sample.Stage switch
            {
                MemorySampleStage.OwnProcess => "сбой: чтение сведений о приложении",
                MemorySampleStage.ProcessSnapshot => "сбой: снимок списка процессов",
                MemorySampleStage.ChildProcesses => "сбой: чтение сведений о дочерних процессах",
                MemorySampleStage.SystemCommit => "сбой: чтение системного commit",
                _ => "замер завершён",
            };
            builder.AppendLine($"  {sample.MeasuredAt:O} | PID {sample.ProcessId} ({sample.ProcessBits} бит) | "
                + $"private bytes {Number(sample.PrivateBytes)} | доступный системный commit {Number(sample.AvailableCommitBytes)} | "
                + $"процессов в системе {Number(sample.SystemProcessCount)} | дочерних {Number(sample.ChildProcessCount)} | {stage}");
        }
    }

    private static void AppendBus(StringBuilder builder, EventBusStatistics? statistics)
    {
        if (statistics is not { } bus)
        {
            builder.AppendLine("Шина: данных нет");

            return;
        }

        builder.AppendLine($"Шина: публикаций {bus.PublishedTotal}, сбоев обработчиков {bus.HandlerFailures}, "
            + $"продолжений запущено {bus.ContinuationsStarted}, упало {bus.ContinuationFailures}");

        foreach (var type in bus.ByType)
        {
            builder.AppendLine($"  {type.EventType}: публикаций {type.PublishCount}, сбоев {type.HandlerFailureCount}, "
                + $"суммарно {type.TotalDuration}, максимум {type.MaxDuration}, последняя {Moment(type.LastPublishedAt)}");
        }

        if (bus.LongestPublications is not { Count: > 0 } publications)
        {
            return;
        }

        builder.AppendLine("Самые долгие публикации шины (время UTC):");
        foreach (var publication in publications)
        {
            builder.AppendLine($"  {publication.EventType} | начало {publication.StartedAt:O} | длительность {publication.Duration:c}");
            if (publication.Handlers.Count == 0)
            {
                builder.AppendLine("    Обработчиков нет");
            }

            foreach (var handler in publication.Handlers)
            {
                builder.AppendLine($"    {handler.Handler} | начало {handler.StartedAt:O} | длительность {handler.Duration:c}");
            }
        }
    }

    private string BuildSnapshot()
    {
        var snapshot = snapshots.Capture(includeHistory: true);
        var builder = new StringBuilder();

        builder.Append("Снимок: ").AppendLine(Moment(snapshot.CapturedAt));

        AppendRuntimeEnvironment(builder);
        AppendErrorSensors(builder);
        AppendStorageHealth(builder);
        AppendMemory(builder, snapshot.Memory);
        AppendMemoryHistory(builder, snapshot.MemoryHistory);
        AppendConnections(builder, snapshot);
        AppendQueueAndJobs(builder, snapshot);
        AppendBus(builder, snapshot.Bus);

        return builder.ToString();
    }
}

using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Twitch.Helix;
using System.Diagnostics.CodeAnalysis;

namespace PoproshaykaBot.Core.Twitch.EventSub;

public sealed class EventSubSubscriptionRetry(
    ITwitchHelixClient helix,
    ITwitchEventSubClient eventSubClient,
    TimeProvider timeProvider,
    ILogger logger)
{
    internal const int MaxAttempts = 8;
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan SlowDelay = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _migrations = new(StringComparer.Ordinal);
    private readonly HashSet<Pending> _running = [];
    private long _epoch;

    public async Task<EventSubSubscribeResult> CreateAsync(
        string type,
        string version,
        IReadOnlyDictionary<string, string> condition,
        string sessionId,
        Func<EventSubSubscribeResult, Task> onRetrySubscribed,
        CancellationToken cancellationToken)
    {
        long epoch;
        string effectiveSessionId;

        lock (_lock)
        {
            epoch = _epoch;
            effectiveSessionId = ResolveSessionIdLocked(sessionId);
        }

        var result = await EventSubSubscriptions.CreateAsync(helix, type, version, condition, effectiveSessionId, logger, cancellationToken);

        if (result.Outcome == EventSubSubscribeOutcome.TakenByOtherSession)
        {
            Schedule(epoch, type, version, condition, effectiveSessionId, onRetrySubscribed, cancellationToken);
        }

        return result;
    }

    public void MigrateSession(string oldSessionId, string newSessionId)
    {
        if (string.IsNullOrEmpty(oldSessionId)
            || string.IsNullOrEmpty(newSessionId)
            || string.Equals(oldSessionId, newSessionId, StringComparison.Ordinal))
        {
            return;
        }

        var migratedCount = 0;

        lock (_lock)
        {
            _migrations[oldSessionId] = newSessionId;

            foreach (var pending in _running)
            {
                if (string.Equals(pending.SessionId, oldSessionId, StringComparison.Ordinal))
                {
                    pending.PreviousSessionId = oldSessionId;
                    pending.SessionId = newSessionId;
                    migratedCount++;
                }
            }
        }

        if (migratedCount > 0)
        {
            logger.LogDebug("Перенесено {Count} повторов подписок EventSub на новую сессию {OldSessionId} → {NewSessionId}",
                migratedCount, oldSessionId, newSessionId);
        }
    }

    public void Cancel()
    {
        foreach (var pending in Detach())
        {
            pending.Cancellation.Cancel();
        }
    }

    [SuppressMessage("Minor Code Smell", "S6667", Justification = "Отмена в ветке catch (OperationCanceledException) when (…IsCancellationRequested) – штатный ход, стек ошибки ничего не добавляет.")]
    public async Task CancelAndDrainAsync(CancellationToken cancellationToken)
    {
        var running = Detach();

        foreach (var pending in running)
        {
            pending.Stopping = true;
            await pending.Cancellation.CancelAsync();
        }

        try
        {
            await Task.WhenAll(running.Select(x => x.Done.Task)).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Повтор подписок EventSub не завершился до отмены остановки ({Count})", running.Length);
        }
    }

    private Pending[] Detach()
    {
        lock (_lock)
        {
            _epoch++;
            _pending.Clear();
            _migrations.Clear();
            return _running.ToArray();
        }
    }

    private string ResolveSessionIdLocked(string sessionId)
    {
        var current = sessionId;

        for (var hop = 0; hop < 8 && _migrations.TryGetValue(current, out var next); hop++)
        {
            current = next;
        }

        return current;
    }

    private void Schedule(
        long epoch,
        string type,
        string version,
        IReadOnlyDictionary<string, string> condition,
        string sessionId,
        Func<EventSubSubscribeResult, Task> onRetrySubscribed,
        CancellationToken cancellationToken)
    {
        Pending pending;
        Pending? replaced;
        string effectiveSessionId;

        lock (_lock)
        {
            if (epoch != _epoch)
            {
                logger.LogDebug("Повтор подписки EventSub {Type} для сессии {SessionId} не ставится: повторы отменены, пока шло первое создание", type, sessionId);
                return;
            }

            effectiveSessionId = ResolveSessionIdLocked(sessionId);
            pending = new(effectiveSessionId)
            {
                PreviousSessionId = string.Equals(effectiveSessionId, sessionId, StringComparison.Ordinal)
                    ? null
                    : sessionId,
            };
            _pending.Remove(type, out replaced);
            _pending[type] = pending;
            _running.Add(pending);
        }

        replaced?.Cancellation.Cancel();

        logger.LogInformation("Подписка EventSub {Type} для сессии {SessionId} будет запрошена повторно: {Attempts} попыток с выдержкой от {FirstSeconds} до {MaxSeconds} с, затем каждые {SlowMinutes} мин",
            type, effectiveSessionId, MaxAttempts, FirstDelay.TotalSeconds, MaxDelay.TotalSeconds, SlowDelay.TotalMinutes);

        _ = RunAsync(type, version, condition, pending, onRetrySubscribed, cancellationToken);
    }

    [SuppressMessage("Minor Code Smell", "S6667", Justification = "Отмена в ветке catch (OperationCanceledException) when (…IsCancellationRequested) – штатный ход, стек ошибки ничего не добавляет.")]
    private async Task RunAsync(
        string type,
        string version,
        IReadOnlyDictionary<string, string> condition,
        Pending pending,
        Func<EventSubSubscribeResult, Task> onRetrySubscribed,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(pending.Cancellation.Token, cancellationToken);
        var token = linked.Token;
        var delay = FirstDelay;
        var lastOutcome = EventSubSubscribeOutcome.TakenByOtherSession;
        Exception? lastError = null;
        var attempt = 0;
        var skipDelay = false;
        List<string>? unconfirmedMigrationIds = null;

        try
        {
            while (true)
            {
                if (!skipDelay)
                {
                    var currentDelay = attempt < MaxAttempts ? delay : SlowDelay;
                    await Task.Delay(currentDelay, timeProvider, token);

                    if (attempt < MaxAttempts)
                    {
                        delay = delay * 2 < MaxDelay ? delay * 2 : MaxDelay;
                    }
                }

                skipDelay = false;
                attempt++;

                var sessionId = pending.SessionId;
                if (!IsPendingCurrent(pending))
                {
                    logger.LogDebug("Повтор подписки EventSub {Type} прекращён: сессия {SessionId} сменилась или закрыта", type, sessionId);
                    return;
                }

                EventSubSubscribeResult result;

                try
                {
                    result = await EventSubSubscriptions.CreateAsync(helix, type, version, condition, sessionId, logger, LogLevel.Debug, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    lastError = ex;
                    logger.LogDebug(ex, "Повтор {Attempt} подписки EventSub {Type}: запрос к Twitch не удался", attempt, type);
                    if (attempt == MaxAttempts)
                    {
                        LogSlowRetryEntered(type, pending.SessionId, lastOutcome, lastError);
                    }

                    continue;
                }

                lastOutcome = result.Outcome;
                lastError = null;

                if (result.Outcome == EventSubSubscribeOutcome.TakenByOtherSession)
                {
                    logger.LogDebug("Повтор {Attempt} подписки EventSub {Type}: подписка всё ещё на другой сессии", attempt, type);
                    if (attempt == MaxAttempts)
                    {
                        LogSlowRetryEntered(type, pending.SessionId, lastOutcome, lastError);
                    }

                    continue;
                }

                if (result.Outcome == EventSubSubscribeOutcome.LookupFailed)
                {
                    logger.LogDebug("Повтор {Attempt} подписки EventSub {Type}: Twitch снова ответил 409, а найти занявшую её подписку не удалось", attempt, type);
                    if (attempt == MaxAttempts)
                    {
                        LogSlowRetryEntered(type, pending.SessionId, lastOutcome, lastError);
                    }

                    continue;
                }

                if (!result.IsSubscribed)
                {
                    return;
                }

                var latestSessionId = pending.SessionId;
                if (!string.Equals(sessionId, latestSessionId, StringComparison.Ordinal)
                    && !pending.Cancellation.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested
                    && IsPendingCurrent(pending))
                {
                    logger.LogDebug("Подписка EventSub {Type} получена повтором во время миграции {OldSessionId} → {NewSessionId} – проверяем на новой сессии",
                        type, sessionId, latestSessionId);

                    if (result.SubscriptionIds.Count > 0)
                    {
                        unconfirmedMigrationIds ??= [];
                        unconfirmedMigrationIds.AddRange(result.SubscriptionIds);
                    }

                    skipDelay = true;
                    continue;
                }

                if (pending.Cancellation.IsCancellationRequested || cancellationToken.IsCancellationRequested || !IsPendingCurrent(pending))
                {
                    if (result.Outcome == EventSubSubscribeOutcome.Reused
                        && !pending.Stopping
                        && !cancellationToken.IsCancellationRequested
                        && IsPendingCurrent(pending))
                    {
                        logger.LogInformation("Подписка EventSub {Type} {SubscriptionIds} найдена повтором после его отмены уже на текущей сессии {SessionId} – её создал новый запрос, не удаляем",
                            type, result.SubscriptionIds, latestSessionId);

                        return;
                    }

                    logger.LogInformation("Подписка EventSub {Type} {SubscriptionIds} получена повтором уже после его отмены или смены сессии {SessionId} – удаляем",
                        type, result.SubscriptionIds, latestSessionId);

                    await EventSubSubscriptions.DeleteDetachedAsync(helix, type, result.SubscriptionIds, logger);
                    return;
                }

                if (unconfirmedMigrationIds is { Count: > 0 })
                {
                    var orphaned = unconfirmedMigrationIds
                        .Where(id => !result.SubscriptionIds.Contains(id, StringComparer.Ordinal))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    unconfirmedMigrationIds = null;

                    if (orphaned.Length > 0)
                    {
                        await EventSubSubscriptions.DeleteDetachedAsync(helix, type, orphaned, logger);
                    }
                }

                logger.LogInformation("Подписка EventSub {Type} получена для сессии {SessionId} с {Attempt}-й попытки повтора ({Outcome})",
                    type, latestSessionId, attempt, result.Outcome);

                await onRetrySubscribed(result);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            logger.LogDebug("Повтор подписки EventSub {Type} для сессии {SessionId} отменён", type, pending.SessionId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Повтор подписки EventSub {Type} для сессии {SessionId} прерван ошибкой – уведомления этого типа не придут до следующего подключения EventSub",
                type, pending.SessionId);
        }
        finally
        {
            if (unconfirmedMigrationIds is { Count: > 0 })
            {
                var orphaned = unconfirmedMigrationIds.Distinct(StringComparer.Ordinal).ToArray();
                await EventSubSubscriptions.DeleteDetachedAsync(helix, type, orphaned, logger);
            }

            Release(type, pending);
        }
    }

    private void LogSlowRetryEntered(string type, string sessionId, EventSubSubscribeOutcome lastOutcome, Exception? lastError)
    {
        if (lastError is not null)
        {
            logger.LogWarning(lastError, "Подписка EventSub {Type} не получена после {Attempts} попыток повтора: последняя сорвалась ошибкой запроса к Twitch – продолжаем редкие проверки каждые {SlowMinutes} мин для сессии {SessionId}",
                type, MaxAttempts, SlowDelay.TotalMinutes, sessionId);
        }
        else if (lastOutcome == EventSubSubscribeOutcome.LookupFailed)
        {
            logger.LogWarning("Подписка EventSub {Type} не получена после {Attempts} попыток повтора: Twitch отвечал 409, а найти занявшую её подписку не удалось – продолжаем редкие проверки каждые {SlowMinutes} мин для сессии {SessionId}",
                type, MaxAttempts, SlowDelay.TotalMinutes, sessionId);
        }
        else
        {
            logger.LogWarning("Подписка EventSub {Type} так и осталась на другой сессии после {Attempts} попыток повтора – продолжаем редкие проверки каждые {SlowMinutes} мин для сессии {SessionId}",
                type, MaxAttempts, SlowDelay.TotalMinutes, sessionId);
        }
    }

    private bool IsPendingCurrent(Pending pending)
    {
        var current = eventSubClient.SessionId;
        if (string.Equals(current, pending.SessionId, StringComparison.Ordinal))
        {
            pending.PreviousSessionId = null;
            return true;
        }

        return pending.PreviousSessionId is { } previous
               && string.Equals(current, previous, StringComparison.Ordinal);
    }

    private void Release(string type, Pending pending)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(type, out var current) && ReferenceEquals(current, pending))
            {
                _pending.Remove(type);
            }

            _running.Remove(pending);
        }

        pending.Done.TrySetResult();
    }

    private sealed class Pending(string sessionId)
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public volatile string SessionId = sessionId;

        public volatile string? PreviousSessionId;

        public volatile bool Stopping;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

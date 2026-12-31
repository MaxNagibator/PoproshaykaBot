using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using System.Globalization;

namespace PoproshaykaBot.Core.YouTube.Quota;

internal sealed class YouTubeQuotaGovernor(
    YouTubeQuotaStore store,
    YouTubeSettingsStore settingsStore,
    TimeProvider timeProvider,
    ILogger<YouTubeQuotaGovernor> logger)
    : IYouTubeQuotaGovernor
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, BucketState> _buckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BucketState> _previous = new(StringComparer.OrdinalIgnoreCase);
    private bool _hydratedFromStore;
    private long _snapshotSequence;
    private int _duplicateWrites;
    private int _sendRetryAfterResponses;
    private int _sendsExpiringBeforeRetry;

    public void RecordDuplicateWrite() => Interlocked.Increment(ref _duplicateWrites);

    public void RecordSendRetryAfter() => Interlocked.Increment(ref _sendRetryAfterResponses);

    public void RecordSendExpiryBeforeRetry() => Interlocked.Increment(ref _sendsExpiringBeforeRetry);

    public bool CanAfford(YouTubeQuotaPriority priority, int cost)
    {
        if (cost <= 0 || priority == YouTubeQuotaPriority.None)
        {
            return false;
        }

        EnsureHydrated();

        var settings = settingsStore.Load();
        var projectKey = YouTubeQuotaPolicy.NormalizeProjectKey(settings);
        var dailyBudget = YouTubeQuotaPolicy.NormalizeBudget(settings.DailyQuotaBudget);
        var window = PacificQuotaClock.GetWindow(timeProvider.GetUtcNow());

        lock (_sync)
        {
            var bucket = GetOrRolloverBucketLocked(projectKey, dailyBudget, window.PacificDate, out _);
            return CanReserveLocked(bucket, dailyBudget, priority, cost);
        }
    }

    public bool TryReserve(
        PlatformAuthRole role,
        YouTubeQuotaPriority priority,
        int cost,
        out YouTubeQuotaLease lease,
        YouTubeQuotaCategory category = YouTubeQuotaCategory.Other)
    {
        if (cost <= 0 || priority == YouTubeQuotaPriority.None)
        {
            lease = YouTubeQuotaLease.Empty;
            return false;
        }

        EnsureHydrated();

        var settings = settingsStore.Load();
        var projectKey = YouTubeQuotaPolicy.NormalizeProjectKey(settings);
        var dailyBudget = YouTubeQuotaPolicy.NormalizeBudget(settings.DailyQuotaBudget);
        var window = PacificQuotaClock.GetWindow(timeProvider.GetUtcNow());
        var normalizedCategory = category == YouTubeQuotaCategory.None ? YouTubeQuotaCategory.Other : category;

        lock (_sync)
        {
            var bucket = GetOrRolloverBucketLocked(projectKey, dailyBudget, window.PacificDate, out _);

            if (!CanReserveLocked(bucket, dailyBudget, priority, cost))
            {
                lease = YouTubeQuotaLease.Empty;
                return false;
            }

            bucket.ReservedUnits += cost;
            lease = new(this, projectKey, window.PacificDate, role, cost, normalizedCategory);
            return true;
        }
    }

    private bool CanReserveLocked(
        BucketState bucket,
        int dailyBudget,
        YouTubeQuotaPriority priority,
        int cost)
    {
        var ceiling = YouTubeQuotaPolicy.GetCeiling(dailyBudget, priority, store.Reliability);
        return !bucket.ExhaustedByServer && bucket.CommittedUnits + bucket.ReservedUnits + cost <= ceiling;
    }

    public void MarkExhaustedFromServer(PlatformAuthRole role)
    {
        EnsureHydrated();

        var settings = settingsStore.Load();
        var projectKey = YouTubeQuotaPolicy.NormalizeProjectKey(settings);
        var window = PacificQuotaClock.GetWindow(timeProvider.GetUtcNow());
        MarkExhaustedFromServer(projectKey, window.PacificDate, role);
    }

    internal void MarkExhaustedFromServer(string projectKey, DateOnly leaseDate, PlatformAuthRole role)
    {
        EnsureHydrated();

        var settings = settingsStore.Load();
        var dailyBudget = YouTubeQuotaPolicy.NormalizeBudget(settings.DailyQuotaBudget);
        var utcNow = timeProvider.GetUtcNow();
        var window = PacificQuotaClock.GetWindow(utcNow);

        YouTubeQuotaDocument? snapshot = null;
        long snapshotSequence = 0;
        var shouldLogWarning = false;

        lock (_sync)
        {
            var bucket = GetOrRolloverBucketLocked(projectKey, dailyBudget, window.PacificDate, out _);
            if (bucket.PacificDate != leaseDate)
            {
                return;
            }

            if (!bucket.ExhaustedByServer || !bucket.ExhaustedWarningLogged)
            {
                shouldLogWarning = !bucket.ExhaustedWarningLogged;
                bucket.ExhaustedByServer = true;
                bucket.ExhaustedWarningLogged = true;
                bucket.UpdatedAtUtc = utcNow;
                snapshot = BuildDocumentSnapshotLocked();
                snapshotSequence = ++_snapshotSequence;
            }
        }

        if (shouldLogWarning)
        {
            logger.LogWarning(
                "YouTube API сообщил об исчерпании суточной квоты (проект={ProjectKey}, роль={Role}, сброс={ResetAt:O})",
                projectKey,
                role,
                window.NextResetAtUtc);
        }

        if (snapshot is not null)
        {
            store.SaveSnapshot(snapshot, snapshotSequence);
        }
    }

    public YouTubeQuotaStatus CaptureDiagnostics()
    {
        EnsureHydrated();

        var settings = settingsStore.Load();
        var projectKey = YouTubeQuotaPolicy.NormalizeProjectKey(settings);
        var dailyBudget = YouTubeQuotaPolicy.NormalizeBudget(settings.DailyQuotaBudget);
        var window = PacificQuotaClock.GetWindow(timeProvider.GetUtcNow());

        lock (_sync)
        {
            var bucket = GetOrRolloverBucketLocked(projectKey, dailyBudget, window.PacificDate, out _);
            var tier1Remaining = bucket.ExhaustedByServer
                ? 0
                : Math.Max(0, dailyBudget - bucket.CommittedUnits - bucket.ReservedUnits);

            return new(
                string.Equals(projectKey, YouTubeQuotaPolicy.UnconfiguredProjectKey, StringComparison.Ordinal) ? null : projectKey,
                window.PacificDate,
                window.NextResetAtUtc,
                dailyBudget,
                bucket.CommittedUnits,
                bucket.ReservedUnits,
                bucket.BotCommittedUnits,
                bucket.BroadcasterCommittedUnits,
                tier1Remaining,
                bucket.ExhaustedByServer,
                store.Reliability,
                store.CanWriteFile,
                BuildCategoryUnitsSnapshotLocked(bucket),
                bucket.LastChangeUtc,
                _previous.TryGetValue(projectKey, out var previous)
                    && previous.PacificDate.DayNumber == window.PacificDate.DayNumber - 1
                    ? new YouTubeQuotaDay(previous.PacificDate, previous.DailyBudget, previous.CommittedUnits,
                        previous.BotCommittedUnits, previous.BroadcasterCommittedUnits, previous.ExhaustedByServer,
                        previous.LastChangeUtc, BuildCategoryUnitsSnapshotLocked(previous), previous.CopyMethods())
                    : null,
                bucket.CopyMethods(),
                Volatile.Read(ref _duplicateWrites),
                Volatile.Read(ref _sendRetryAfterResponses),
                Volatile.Read(ref _sendsExpiringBeforeRetry));
        }
    }

    internal void Commit(string projectKey, DateOnly leaseDate, PlatformAuthRole role, YouTubeQuotaCategory category,
        int reserved, string? method, bool minimumOnly)
    {
        var cost = minimumOnly ? 1 : reserved;
        EnsureHydrated();

        var settings = settingsStore.Load();
        var dailyBudget = YouTubeQuotaPolicy.NormalizeBudget(settings.DailyQuotaBudget);
        var utcNow = timeProvider.GetUtcNow();
        var window = PacificQuotaClock.GetWindow(utcNow);
        var normalizedCategory = category == YouTubeQuotaCategory.None ? YouTubeQuotaCategory.Other : category;

        YouTubeQuotaDocument snapshot;
        long snapshotSequence;

        lock (_sync)
        {
            var bucket = GetOrRolloverBucketLocked(projectKey, dailyBudget, window.PacificDate, out _);

            if (bucket.PacificDate == leaseDate)
            {
                bucket.ReservedUnits = Math.Max(0, bucket.ReservedUnits - reserved);
            }

            bucket.CommittedUnits += cost;
            if (method is not null)
            {
                var usage = bucket.Methods.GetValueOrDefault(method);
                bucket.Methods[method] = new((usage?.Calls ?? 0) + 1, (usage?.Units ?? 0) + cost,
                    (usage?.MinimumCostCalls ?? 0) + (minimumOnly ? 1 : 0));
            }

            if (role == PlatformAuthRole.Bot)
            {
                bucket.BotCommittedUnits += cost;
            }
            else if (role == PlatformAuthRole.Broadcaster)
            {
                bucket.BroadcasterCommittedUnits += cost;
            }

            bucket.CategoryUnits[normalizedCategory] = bucket.CategoryUnits.GetValueOrDefault(normalizedCategory) + cost;
            bucket.DailyBudget = dailyBudget;
            bucket.UpdatedAtUtc = utcNow;
            snapshot = BuildDocumentSnapshotLocked();
            snapshotSequence = ++_snapshotSequence;
        }

        store.SaveSnapshot(snapshot, snapshotSequence);
    }

    internal void Refund(string projectKey, DateOnly leaseDate, int cost)
    {
        lock (_sync)
        {
            if (_buckets.TryGetValue(projectKey, out var bucket) && bucket.PacificDate == leaseDate)
            {
                bucket.ReservedUnits = Math.Max(0, bucket.ReservedUnits - cost);
            }
        }
    }

    private void EnsureHydrated()
    {
        if (Volatile.Read(ref _hydratedFromStore))
        {
            return;
        }

        var loaded = store.EnsureLoaded();

        lock (_sync)
        {
            if (_hydratedFromStore)
            {
                return;
            }

            Restore(loaded.Projects, _buckets);
            Restore(loaded.PreviousProjects, _previous);
            _hydratedFromStore = true;
        }

        static void Restore(Dictionary<string, YouTubeQuotaProjectRecord> records, Dictionary<string, BucketState> target)
        {
            foreach (var (key, record) in records)
            {
                if (!DateOnly.TryParseExact(
                        record.PacificDate,
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var date))
                {
                    continue;
                }

                var bucketState = new BucketState
                {
                    PacificDate = date,
                    DailyBudget = record.DailyBudget,
                    CommittedUnits = record.CommittedUnits,
                    BotCommittedUnits = record.BotCommittedUnits,
                    BroadcasterCommittedUnits = record.BroadcasterCommittedUnits,
                    ExhaustedByServer = record.ExhaustedByServer,
                    UpdatedAtUtc = record.UpdatedAtUtc,
                };

                if (record.CategoryUnits is not null)
                {
                    foreach (var (rawCategory, units) in record.CategoryUnits)
                    {
                        if (units > 0
                            && Enum.TryParse<YouTubeQuotaCategory>(rawCategory, ignoreCase: true, out var parsedCategory)
                            && parsedCategory != YouTubeQuotaCategory.None)
                        {
                            bucketState.CategoryUnits[parsedCategory] =
                                bucketState.CategoryUnits.GetValueOrDefault(parsedCategory) + units;
                        }
                    }
                }

                if (record.Methods is not null)
                {
                    var remaining = record.CommittedUnits;
                    foreach (var (method, usage) in record.Methods)
                    {
                        if (usage is { Calls: > 0 } && usage.Calls <= usage.Units && usage.Units <= remaining
                            && method is "channels.list" or "liveBroadcasts.list" or "videos.list" or "liveBroadcasts.update"
                                or "liveChatMessages.list" or "liveChatMessages.streamList" or "liveChatMessages.insert"
                                or "liveChatMessages.insert (poll)" or "liveChatMessages.transition"
                                or "liveChatMessages.delete" or "liveChatBans.insert")
                        {
                            bucketState.Methods[method] = usage.MinimumCostCalls >= 0 && usage.MinimumCostCalls <= usage.Calls
                                ? usage : usage with { MinimumCostCalls = 0 };
                            remaining -= usage.Units;
                        }
                    }
                }

                target[key] = bucketState;
            }
        }
    }

    private BucketState GetOrRolloverBucketLocked(
        string projectKey,
        int dailyBudget,
        DateOnly currentPacificDate,
        out bool rolledOver)
    {
        rolledOver = false;

        if (!_buckets.TryGetValue(projectKey, out var bucket))
        {
            bucket = new()
            {
                PacificDate = currentPacificDate,
                DailyBudget = dailyBudget,
            };

            _buckets[projectKey] = bucket;
            return bucket;
        }

        if (bucket.PacificDate != currentPacificDate)
        {
            if (bucket.PacificDate.DayNumber == currentPacificDate.DayNumber - 1 && bucket.HasUsage)
            {
                _previous[projectKey] = bucket;
            }
            else
            {
                _previous.Remove(projectKey);
            }

            bucket = new() { PacificDate = currentPacificDate, DailyBudget = dailyBudget };
            _buckets[projectKey] = bucket;
            rolledOver = true;
        }
        else
        {
            bucket.DailyBudget = dailyBudget;
        }

        return bucket;
    }

    private YouTubeQuotaDocument BuildDocumentSnapshotLocked()
    {
        var doc = YouTubeQuotaDocument.CreateEmpty();

        CopyUsage(_buckets, doc.Projects);
        CopyUsage(_previous, doc.PreviousProjects);
        return doc;
    }

    private static void CopyUsage(Dictionary<string, BucketState> buckets, Dictionary<string, YouTubeQuotaProjectRecord> target)
    {
        foreach (var (key, bucket) in buckets)
        {
            if (!bucket.HasUsage)
            {
                continue;
            }

            Dictionary<string, int>? categoryUnits = null;
            if (bucket.CategoryUnits.Count > 0)
            {
                categoryUnits = bucket.CategoryUnits
                    .Where(static kv => kv.Value > 0)
                    .ToDictionary(static kv => kv.Key.ToString(), static kv => kv.Value, StringComparer.Ordinal);

                if (categoryUnits.Count == 0)
                {
                    categoryUnits = null;
                }
            }

            target[key] = new()
            {
                PacificDate = bucket.PacificDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DailyBudget = bucket.DailyBudget,
                CommittedUnits = bucket.CommittedUnits,
                BotCommittedUnits = bucket.BotCommittedUnits,
                BroadcasterCommittedUnits = bucket.BroadcasterCommittedUnits,
                CategoryUnits = categoryUnits,
                Methods = bucket.CopyMethods(),
                ExhaustedByServer = bucket.ExhaustedByServer,
                UpdatedAtUtc = bucket.UpdatedAtUtc,
            };
        }
    }

    private static Dictionary<YouTubeQuotaCategory, int> BuildCategoryUnitsSnapshotLocked(BucketState bucket)
    {
        var snapshot = new Dictionary<YouTubeQuotaCategory, int>();
        foreach (var (category, units) in bucket.CategoryUnits)
        {
            if (units > 0)
            {
                snapshot[category] = units;
            }
        }

        return snapshot;
    }

    private sealed class BucketState
    {
        public DateOnly PacificDate { get; set; }

        public int DailyBudget { get; set; }

        public int CommittedUnits { get; set; }

        public int BotCommittedUnits { get; set; }

        public int BroadcasterCommittedUnits { get; set; }

        public Dictionary<YouTubeQuotaCategory, int> CategoryUnits { get; } = [];

        public Dictionary<string, YouTubeMethodUsage> Methods { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, YouTubeMethodUsage>? CopyMethods() =>
            Methods.Count == 0 ? null : new(Methods, StringComparer.Ordinal);

        public int ReservedUnits { get; set; }

        public bool ExhaustedByServer { get; set; }

        public bool ExhaustedWarningLogged { get; set; }

        public DateTimeOffset UpdatedAtUtc { get; set; }

        public DateTimeOffset? LastChangeUtc => UpdatedAtUtc == default ? null : UpdatedAtUtc.ToUniversalTime();

        public bool HasUsage => CommittedUnits != 0 || ExhaustedByServer || BotCommittedUnits != 0 || BroadcasterCommittedUnits != 0;
    }
}

using System.Security.Cryptography;
using System.Text;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

internal sealed class ChannelCatalogRoleVerification(
    ChannelCatalogDraft draft,
    IReadOnlyDictionary<StreamingPlatform, IPlatformChannelAdapter> adapters,
    TimeProvider timeProvider,
    IUiDispatcher? uiDispatcher,
    TimeSpan autoVerifyDelay,
    ILogger<ChannelCatalogSettingsSectionViewModel>? logger,
    Func<bool> isDisposed,
    Action verificationChanged,
    Action<StreamingPlatform> catalogStateChanged)
{
    private readonly Dictionary<RoleVerifyKey, (string? AccountId, string ContextId, bool HasRoleGrant)> _lastRoleAssignments = [];
    private readonly Dictionary<RoleVerifyKey, CancellationTokenSource> _roleVerifyCts = [];
    private readonly Dictionary<ChannelAccountRoleViewModel, RoleVerificationAttempt> _activeRoleVerifications = [];
    private readonly Dictionary<RoleVerifyKey, IUiTimer> _roleVerifyTimers = [];
    private int _activeChannelChecks;

    public bool IsCheckingPlatform => _activeChannelChecks != 0;

    public void ClearAssignments() => _lastRoleAssignments.Clear();

    public void OnAssignmentsEdited(ChannelCatalogItemViewModel item)
    {
        foreach (var role in item.Roles)
        {
            var key = new RoleVerifyKey(item.Platform, item.ChannelId, role.Role);
            var current = (role.AccountId, role.ContextId, role.HasRoleGrant);
            if (!_lastRoleAssignments.TryGetValue(key, out var previous) || previous != current)
            {
                _lastRoleAssignments[key] = current;
                if (!role.HasAssignedAccount)
                {
                    CancelRoleVerification(key);
                }
                else if (!App.IsHeadless && role.HasRoleGrant && role.NeedsVerification && adapters.ContainsKey(item.Platform))
                {
                    ScheduleAutoRoleVerification(item, role);
                }
            }
        }
    }

    public Task VerifyAccessAsync(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role) =>
        VerifyAccessAsync(item, role, manageRoleCts: true, CancellationToken.None);

    public Task VerifyAccessAsync(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role, CancellationToken ct) =>
        VerifyAccessAsync(item, role, manageRoleCts: true, ct);

    private async Task VerifyAccessAsync(
        ChannelCatalogItemViewModel item,
        ChannelAccountRoleViewModel role,
        bool manageRoleCts,
        CancellationToken ct)
    {
        var key = new RoleVerifyKey(item.Platform, item.ChannelId, role.Role);
        if (manageRoleCts)
        {
            CancelRoleVerification(key);
        }

        if (string.IsNullOrWhiteSpace(role.AccountId))
        {
            role.SetStatus("Сначала выберите или подключите аккаунт.", StatusSeverity.Warning);
            return;
        }

        if (!adapters.TryGetValue(item.Platform, out var adapter))
        {
            role.SetStatus("Адаптер площадки не зарегистрирован.", StatusSeverity.Error);
            return;
        }

        var contextId = role.ContextId;
        var accountId = role.AccountId;
        var previous = _activeRoleVerifications.GetValueOrDefault(role);
        var attempt = previous is not null && previous.ContextId == contextId && previous.AccountId == accountId
            ? previous with { }
            : new RoleVerificationAttempt(contextId, accountId, role.Status, role.StatusSeverity);
        _activeRoleVerifications[role] = attempt;
        role.IsBusy = true;
        role.SetStatus("Проверяем доступ…", StatusSeverity.Info);
        logger?.ChannelRoleVerificationStarted(role.Role, item.ChannelId, item.Platform);
        try
        {
            ChannelAccessVerification result;
            try
            {
                result = await adapter.VerifyChannelAccessAsync(new(item.Platform, item.ChannelId), role.Role, contextId, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result = new(false, null, "Проверка отменена.", IsInconclusive: true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.ChannelRoleVerificationFailed(role.Role, item.ChannelId, item.Platform, exception.GetType().Name);
                result = new(false, null, StreamingErrorMessages.SafeMessage(exception), IsInconclusive: true);
            }

            ct.ThrowIfCancellationRequested();
            if (isDisposed() || !CanApplyResult())
            {
                return;
            }

            if (!result.IsInconclusive && (!result.IsAllowed || string.IsNullOrWhiteSpace(result.SubjectId) || accountId != result.SubjectId))
            {
                logger?.ChannelRoleVerificationDenied(role.Role, item.ChannelId, item.Platform);
            }

            role.SetVerification(result);
            verificationChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (CanApplyResult())
            {
                role.SetStatus(attempt.PreviousStatus, attempt.PreviousSeverity);
            }

            throw;
        }
        finally
        {
            if (IsCurrentAttempt())
            {
                _activeRoleVerifications.Remove(role);
                role.IsBusy = false;
            }
        }

        bool IsCurrentAttempt() => ReferenceEquals(_activeRoleVerifications.GetValueOrDefault(role), attempt);

        bool CanApplyResult() =>
            IsCurrentAttempt() && draft.Channels.Contains(item) && contextId == role.ContextId && accountId == role.AccountId;
    }

    public void TrackAssignments(ChannelCatalogItemViewModel item)
    {
        foreach (var role in item.Roles)
        {
            _lastRoleAssignments[new(item.Platform, item.ChannelId, role.Role)] = (role.AccountId, role.ContextId, role.HasRoleGrant);
        }
    }

    private void ScheduleAutoRoleVerification(ChannelCatalogItemViewModel item, ChannelAccountRoleViewModel role)
    {
        var key = new RoleVerifyKey(item.Platform, item.ChannelId, role.Role);
        CancelRoleVerification(key);
        var cts = new CancellationTokenSource();
        _roleVerifyCts[key] = cts;
        var accountId = role.AccountId;
        var contextId = role.ContextId;

        async Task RunAutoVerifyAsync()
        {
            if (cts.IsCancellationRequested || isDisposed())
            {
                return;
            }

            if (!draft.Channels.Contains(item) || role.AccountId != accountId || role.ContextId != contextId || !role.HasRoleGrant)
            {
                return;
            }

            try
            {
                await VerifyAccessAsync(item, role, manageRoleCts: false, cts.Token);
            }
            finally
            {
                if (_roleVerifyCts.TryGetValue(key, out var active) && ReferenceEquals(active, cts))
                {
                    _roleVerifyCts.Remove(key);
                }

                cts.Dispose();
            }
        }

        if (uiDispatcher is not null)
        {
            var delay = autoVerifyDelay > TimeSpan.Zero ? autoVerifyDelay : TimeSpan.FromMilliseconds(1);
            IUiTimer? timer = null;
            timer = uiDispatcher.CreateTimer(delay, () =>
            {
                timer?.Stop();
                if (_roleVerifyTimers.TryGetValue(key, out var currentTimer) && ReferenceEquals(currentTimer, timer))
                {
                    _roleVerifyTimers.Remove(key);
                }

                _ = UiAsync.RunGuardedAsync(
                    RunAutoVerifyAsync,
                    exception => logger?.LogWarning(exception, "Ошибка автопроверки роли {Role} на канале {ChannelId}", role.Role, item.ChannelId));
            });
            _roleVerifyTimers[key] = timer;
            timer.Start();
            return;
        }

        _ = UiAsync.RunGuardedAsync(async () =>
        {
            if (autoVerifyDelay > TimeSpan.Zero)
            {
                await Task.Delay(autoVerifyDelay, timeProvider, cts.Token);
            }

            await RunAutoVerifyAsync();
        }, exception => logger?.LogWarning(exception, "Ошибка автопроверки роли {Role} на канале {ChannelId}", role.Role, item.ChannelId));
    }

    private void CancelRoleVerification(RoleVerifyKey key)
    {
        if (_roleVerifyTimers.Remove(key, out var timer))
        {
            timer.Stop();
        }

        if (_roleVerifyCts.Remove(key, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    public void RemoveChannel(StreamingPlatform platform, string channelId)
    {
        CancelRoleVerification(new(platform, channelId, PlatformAuthRole.Bot));
        CancelRoleVerification(new(platform, channelId, PlatformAuthRole.Broadcaster));
        _lastRoleAssignments.Remove(new(platform, channelId, PlatformAuthRole.Bot));
        _lastRoleAssignments.Remove(new(platform, channelId, PlatformAuthRole.Broadcaster));
    }

    public void CancelPending()
    {
        foreach (var timer in _roleVerifyTimers.Values)
        {
            timer.Stop();
        }

        _roleVerifyTimers.Clear();
        foreach (var cts in _roleVerifyCts.Values)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }

        _roleVerifyCts.Clear();
    }

    public string BuildCheckFingerprint(StreamingPlatform platform, Func<StreamingPlatform, IReadOnlyList<PlatformAccount>?> listAccounts,
        bool includeVerification)
    {
        var builder = new StringBuilder();
        builder.Append(platform).Append('|')
            .Append((int)draft.GetSwitchMode(platform)).Append('|')
            .Append(draft.GetActiveChannelId(platform) ?? string.Empty).Append('|')
            .Append(draft.GetPreselectedNextId(platform) ?? string.Empty).Append('|');

        foreach (var channel in draft.Channels.Where(c => c.Platform == platform).OrderBy(c => c.ChannelId, StringComparer.Ordinal))
        {
            builder.Append(channel.ChannelId).Append(':')
                .Append(channel.DisplayName).Append(':')
                .Append(channel.Handle).Append(':')
                .Append(channel.MonitoringEnabled).Append(':')
                .Append(channel.ObsOutputName).Append(':');
            foreach (var role in channel.Roles.OrderBy(static r => (int)r.Role))
            {
                builder.Append((int)role.Role).Append(':')
                    .Append(role.AccountId ?? string.Empty).Append(':')
                    .Append(role.ContextId).Append(':')
                    .Append(role.HasRoleGrant).Append(':');
                if (includeVerification)
                {
                    builder.Append(role.NeedsVerification).Append(':');
                }
            }
            builder.Append(';');
        }

        var accounts = listAccounts(platform) ?? [];
        foreach (var account in accounts.OrderBy(static a => a.Key.AccountId, StringComparer.Ordinal))
        {
            builder.Append(account.Key.AccountId).Append(':');
            foreach (var auth in account.Authorizations.OrderBy(static a => (int)a.Role).ThenBy(static a => a.ContextId, StringComparer.Ordinal))
            {
                builder.Append((int)auth.Role).Append(':').Append(auth.ContextId).Append(':').Append(auth.HasToken).Append(':');
            }
            builder.Append(';');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash);
    }

    public async Task<MultistreamStepCheckState> CheckPlatformChannelsAsync(
        StreamingPlatform platform,
        bool force,
        Action<int, int, string>? reportProgress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var checkedAt = timeProvider.GetUtcNow();
        var channels = draft.Channels.Where(c => c.Platform == platform).ToArray();
        if (channels.Length == 0)
        {
            return MultistreamStepCheckState.Neutral(
                "Каналы не добавлены",
                "Добавьте хотя бы один канал на этой площадке.",
                checkedAt);
        }

        var errors = new List<string>();
        var warnings = new List<string>();
        var verifiedCount = 0;
        var skippedQuotaCount = 0;
        var verificationChangedDuringCheck = false;
        var started = 0;

        _activeChannelChecks++;
        try
        {
            foreach (var channel in channels)
            {
                ct.ThrowIfCancellationRequested();
                reportProgress?.Invoke(started++, channels.Length, $"Проверяем канал «{channel.DisplayName}»");
                if (!string.IsNullOrWhiteSpace(channel.ObsOutputDuplicateWarning))
                {
                    warnings.Add($"Канал «{channel.DisplayName}»: {channel.ObsOutputDuplicateWarning}");
                }

                foreach (var role in channel.Roles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!role.HasAssignedAccount)
                    {
                        if (role.Role == PlatformAuthRole.Bot && role.CanManageAccount)
                        {
                            warnings.Add($"Канал «{channel.DisplayName}»: не назначен аккаунт бота.");
                        }

                        continue;
                    }

                    if (role.NeedsRoleGrant)
                    {
                        errors.Add($"Канал «{channel.DisplayName}» ({role.Title}): {role.Status}");
                        continue;
                    }

                    if (platform == StreamingPlatform.YouTube && !force && !role.NeedsVerification)
                    {
                        verifiedCount++;
                        skippedQuotaCount++;
                        continue;
                    }

                    if (!adapters.ContainsKey(platform))
                    {
                        continue;
                    }

                    var neededBefore = role.NeedsVerification;
                    await VerifyAccessAsync(channel, role, ct);
                    ct.ThrowIfCancellationRequested();

                    verificationChangedDuringCheck |= neededBefore != role.NeedsVerification;
                    if (role.StatusSeverity == StatusSeverity.Warning)
                    {
                        warnings.Add($"Канал «{channel.DisplayName}» ({role.Title}): {role.Status}");
                    }
                    else if (role.NeedsVerification)
                    {
                        errors.Add($"Канал «{channel.DisplayName}» ({role.Title}): {role.Status}");
                    }
                    else
                    {
                        verifiedCount++;
                    }
                }
            }
        }
        finally
        {
            _activeChannelChecks--;
        }

        if (verificationChangedDuringCheck)
        {
            catalogStateChanged(platform);
        }

        if (errors.Count > 0)
        {
            var details = string.Join("\n", errors.Concat(warnings).Distinct(StringComparer.Ordinal));
            return MultistreamStepCheckState.Error("Доступ к каналам требует проверки", details, checkedAt);
        }

        if (warnings.Count > 0)
        {
            var details = string.Join("\n", warnings.Distinct(StringComparer.Ordinal));
            return MultistreamStepCheckState.Warning("Есть незавершённые настройки каналов", details, checkedAt);
        }

        var readyDetails = $"Каналов: {channels.Length}, подтверждено ролей: {verifiedCount}.";
        if (skippedQuotaCount > 0)
        {
            readyDetails += $" Ранее проверенные роли YouTube ({skippedQuotaCount}) пропущены для экономии квоты.";
        }

        return MultistreamStepCheckState.Ready("Каналы и роли готовы", readyDetails, checkedAt);
    }

    private readonly record struct RoleVerifyKey(StreamingPlatform Platform, string ChannelId, PlatformAuthRole Role);

    private sealed record RoleVerificationAttempt(string ContextId, string? AccountId, string PreviousStatus, StatusSeverity PreviousSeverity);
}

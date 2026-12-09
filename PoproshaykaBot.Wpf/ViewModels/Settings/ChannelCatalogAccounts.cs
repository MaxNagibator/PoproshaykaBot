using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

internal sealed class ChannelCatalogAccounts(
    IReadOnlyDictionary<StreamingPlatform, IPlatformChannelAdapter> adapters,
    IReadOnlyDictionary<StreamingPlatform, IPlatformAccountDirectory> accountDirectories,
    IReadOnlyDictionary<StreamingPlatform, IPlatformAccountLogin> accountLogins,
    SettingsManager? settingsManager,
    YouTubeSettingsStore? youtubeSettingsStore,
    YouTubeAccountsStore? youtubeAccountsStore,
    ILogger<ChannelCatalogSettingsSectionViewModel>? logger,
    IEventBus? eventBus,
    Func<bool> isAuthorizing,
    Action<bool> setAuthorizing,
    Action<StreamingPlatform> accountsChanged)
{
    private readonly Dictionary<StreamingPlatform, Func<string?>> _unsavedCredentialChecks = [];

    public bool CanAuthorize(StreamingPlatform platform) => accountLogins.GetValueOrDefault(platform)?.CanAuthorize == true;

    public void SetCredentialDrafts(OAuthSettingsViewModel? twitch, YouTubeSettingsSectionViewModel? youtube)
    {
        _unsavedCredentialChecks.Clear();
        if (twitch is not null && settingsManager is not null)
        {
            _unsavedCredentialChecks[StreamingPlatform.Twitch] = () =>
                PlatformStep1Readiness.EvaluateTwitch(twitch, settingsManager).MissingReason;
        }

        if (youtube is not null && youtubeSettingsStore is not null && youtubeAccountsStore is not null)
        {
            _unsavedCredentialChecks[StreamingPlatform.YouTube] = () =>
                PlatformStep1Readiness.EvaluateYouTube(youtube, youtubeSettingsStore, youtubeAccountsStore).MissingReason;
        }
    }

    public async Task<AuthorizedAccount?> AuthorizeAccountAsync(
        StreamingPlatform platform, PlatformAuthRole role, Action<string, StatusSeverity> report, bool useDefaultContext = false)
    {
        if (isAuthorizing())
        {
            report("Дождитесь завершения текущего входа.", StatusSeverity.Info);
            return null;
        }

        if (_unsavedCredentialChecks.TryGetValue(platform, out var check) && check() is { } unsavedWarning)
        {
            report(unsavedWarning, StatusSeverity.Warning);
            return null;
        }

        if (!accountLogins.TryGetValue(platform, out var login))
        {
            return null;
        }

        setAuthorizing(true);
        report("Ожидаем вход на площадке…", StatusSeverity.Info);
        logger?.ChannelAuthorizationStarted(platform, role);
        try
        {
            var result = await login.AuthorizeAsync(
                new(
                    [role],
                    null,
                    null,
                    [],
                    false,
                    ForceDefaultContext: useDefaultContext,
                    PreferDefaultContextWhenEmpty: useDefaultContext),
                CancellationToken.None);
            var grant = result.ChangedAuthorizations.FirstOrDefault(g => g.Role == role)
                ?? (result.ChangedAuthorizations.Count > 0 ? result.ChangedAuthorizations[0] : null);
            if (grant is null || string.IsNullOrWhiteSpace(grant.SubjectId))
            {
                report(result.Message, result.Severity);
                logger?.ChannelAuthorizationIncomplete(platform, role);
                return null;
            }

            var persisted = accountDirectories.GetValueOrDefault(platform)?.VerifyPersistedAuthorization(
                grant.Role, grant.ContextId, grant.SubjectId) ?? true;
            if (!persisted)
            {
                report("Аккаунт действует до перезапуска. Записать авторизацию в файл не удалось.", StatusSeverity.Warning);
                logger?.ChannelAuthorizationIncomplete(platform, role);
                return null;
            }

            var display = grant.DisplayLabel ?? grant.Label;
            var ownChannel = result.OwnChannel ?? new ResolvedChannelIdentity(
                new(platform, grant.SubjectId), display, display, string.Empty);
            report($"Аккаунт «{ownChannel.DisplayName}» подключён.", StatusSeverity.Success);
            accountsChanged(platform);
            if (eventBus is not null)
            {
                await eventBus.PublishAsync(
                    new PlatformAuthorizationRefreshed(platform, role, grant.ContextId),
                    CancellationToken.None);
            }

            return new(grant.ContextId, ownChannel);
        }
        catch (OperationCanceledException)
        {
            report("Вход отменён.", StatusSeverity.Info);
            return null;
        }
        catch (Exception exception)
        {
            logger?.ChannelAuthorizationFailed(platform, role, exception.GetType().Name);
            report($"Не удалось подключить аккаунт. {StreamingErrorMessages.SafeMessage(exception)}", StatusSeverity.Error);
            return null;
        }
        finally
        {
            setAuthorizing(false);
        }
    }

    public void PreFillSignedInAccounts(ChannelCatalogEntry entry, StreamingPlatform platform, string channelId)
    {
        var accounts = ListAccounts(platform);
        if (accounts is not { Count: > 0 })
        {
            return;
        }

        if (FindPreferredGrant(accounts, PlatformAuthRole.Bot, channelId) is { } bot)
        {
            entry.BotAccountId = bot.AccountId;
            entry.BotContextId = AuthContextIds.Normalize(bot.ContextId);
        }

        if (FindPreferredGrant(accounts, PlatformAuthRole.Broadcaster, channelId) is { } broadcaster)
        {
            entry.BroadcasterAccountId = broadcaster.AccountId;
            entry.BroadcasterContextId = AuthContextIds.Normalize(broadcaster.ContextId);
        }
    }

    private static (string AccountId, string ContextId)? FindPreferredGrant(
        IReadOnlyList<PlatformAccount> accounts,
        PlatformAuthRole role,
        string channelId)
    {
        var candidates = accounts
            .SelectMany(account => account.Authorizations
                .Where(grant => grant.Role == role && grant.HasToken)
                .Select(grant => (AccountId: account.Key.AccountId, grant.ContextId, grant.IsDefault)))
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.AccountId))
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        if (role == PlatformAuthRole.Broadcaster)
        {
            var matched = candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.AccountId, channelId, StringComparison.Ordinal));
            return string.IsNullOrWhiteSpace(matched.AccountId)
                ? null
                : (matched.AccountId, matched.ContextId);
        }

        var chosen = candidates.FirstOrDefault(static candidate => candidate.IsDefault);
        if (string.IsNullOrWhiteSpace(chosen.AccountId))
        {
            chosen = candidates[0];
        }

        return (chosen.AccountId, chosen.ContextId);
    }

    public IReadOnlyList<PlatformAccount>? ListAccounts(StreamingPlatform platform)
    {
        var accounts = adapters.GetValueOrDefault(platform)?.ListAccounts()
            ?? accountDirectories.GetValueOrDefault(platform)?.ListAccounts();
        return accounts?.Where(account => account.Key.Platform == platform).ToArray();
    }

    internal sealed record AuthorizedAccount(string ContextId, ResolvedChannelIdentity OwnChannel);
}

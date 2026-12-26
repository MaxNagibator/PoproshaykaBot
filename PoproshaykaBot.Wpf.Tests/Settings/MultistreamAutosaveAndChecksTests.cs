using KeepShell.Services;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Settings;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.IO;
using System.Reflection;

using static PoproshaykaBot.Wpf.Tests.Settings.MultistreamSettingsTestSupport;

namespace PoproshaykaBot.Wpf.Tests.Settings;

[TestFixture]
public sealed class MultistreamAutosaveAndChecksTests
{
    [Test]
    public async Task Autosave_debounces_text_fields_and_saves_toggles_and_pickers_immediately()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.Page.OnEnter();

        harness.OAuth.ClientId = "twitch-debounced";
        harness.YouTube.ProjectId = "yt-project-debounced";
        harness.Groups.AddGroupCommand.Execute(null);
        await Task.Yield();
        Assert.That(harness.CatalogStore.Load().Groups, Has.Count.EqualTo(1), "Добавление группы должно сохраняться немедленно");

        harness.Groups.Groups[0].Name = "Своя группа";

        Assert.Multiple(() =>
        {
            Assert.That(harness.Autosave.HasPendingWork, Is.True);
            Assert.That(harness.Manager.Current.Twitch.ClientId, Is.Not.EqualTo("twitch-debounced"));
            Assert.That(harness.YouTubeSettingsStore.Load().ProjectId, Is.Not.EqualTo("yt-project-debounced"));
            Assert.That(harness.CatalogStore.Load().Groups[0].Name, Is.Not.EqualTo("Своя группа"));
        });

        harness.YouTube.Enabled = true;
        harness.Basic.FetchRecentMessages = !harness.Basic.FetchRecentMessages;
        harness.Basic.ChatDisplayAccount = PlatformAuthRole.Broadcaster;
        harness.BotLifecycle.Platforms.Single(p => p.Platform == StreamingPlatform.Twitch).AutoConnectOnStreamOnline = true;
        await Task.Yield();

        Assert.Multiple(() =>
        {
            Assert.That(harness.YouTubeSettingsStore.Load().Enabled, Is.True);
            Assert.That(harness.Manager.Current.Twitch.ChatDisplayAccount, Is.EqualTo(PlatformAuthRole.Broadcaster));
            Assert.That(harness.PlatformLifecycleStore.Load().Platforms[StreamingPlatform.Twitch].AutoConnectOnStreamOnline, Is.True);
            Assert.That(harness.Manager.Current.Twitch.BotLifecycleAutomation.AutoConnectOnStreamOnline, Is.True);
        });

        foreach (var timer in harness.Dispatcher.Timers.Where(t => t.Interval == TimeSpan.FromMilliseconds(250)))
        {
            timer.Tick();
        }
        await Task.Yield();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Autosave.HasPendingWork, Is.False);
            Assert.That(harness.Manager.Current.Twitch.ClientId, Is.EqualTo("twitch-debounced"));
            Assert.That(harness.YouTubeSettingsStore.Load().ProjectId, Is.EqualTo("yt-project-debounced"));
            Assert.That(harness.CatalogStore.Load().Groups[0].Name, Is.EqualTo("Своя группа"));
            Assert.That(harness.Settings.HasChanges, Is.False);
        });
    }

    [Test]
    public async Task Autosave_retains_invalid_inputs_without_writing_to_disk_preserves_unrelated_dirty_edits_and_discards_invalid()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.Page.OnEnter();

        var initialRedirect = harness.Manager.Current.Twitch.RedirectUri;
        var initialQuota = harness.YouTubeSettingsStore.Load().DailyQuotaBudget;

        harness.RateLimiting.MessagesAllowedInPeriod = 42;
        Assert.That(harness.Settings.HasChanges, Is.True);

        harness.OAuth.ClientId = "valid-client";
        await harness.Autosave.FlushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Manager.Current.Twitch.ClientId, Is.EqualTo("valid-client"));
            Assert.That(harness.Manager.Current.Twitch.MessagesAllowedInPeriod, Is.Not.EqualTo(42));
            Assert.That(harness.Settings.HasChanges, Is.True, "Несвязанные грязные правки SettingsPage не должны сбрасываться");
        });

        harness.Groups.AddGroupCommand.Execute(null);
        await Task.Yield();
        var initialGroupName = harness.CatalogStore.Load().Groups[0].Name;

        harness.OAuth.RedirectUri = "invalid-uri";
        harness.YouTube.DailyQuotaBudgetText = "0";
        harness.Groups.Groups[0].Name = "   ";

        var flushed = await harness.Autosave.FlushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(flushed, Is.False);
            Assert.That(harness.Autosave.HasInvalidDrafts, Is.True);
            Assert.That(harness.Autosave.Status.HasValidationError, Is.True);
            Assert.That(harness.Autosave.HasValidationError(StreamingPlatform.Twitch), Is.True);
            Assert.That(harness.Autosave.HasValidationError(StreamingPlatform.YouTube), Is.True);
            Assert.That(harness.OAuth.RedirectUri, Is.EqualTo("invalid-uri"));
            Assert.That(harness.YouTube.DailyQuotaBudgetText, Is.EqualTo("0"));
            Assert.That(harness.Groups.Groups[0].Name, Is.EqualTo("   "));
            Assert.That(harness.Manager.Current.Twitch.RedirectUri, Is.EqualTo(initialRedirect));
            Assert.That(harness.YouTubeSettingsStore.Load().DailyQuotaBudget, Is.EqualTo(initialQuota));
            Assert.That(harness.CatalogStore.Load().Groups[0].Name, Is.EqualTo(initialGroupName));
        });

        harness.Autosave.DiscardInvalidDrafts();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Autosave.HasInvalidDrafts, Is.False);
            Assert.That(harness.OAuth.RedirectUri, Is.EqualTo(initialRedirect));
            Assert.That(harness.YouTube.DailyQuotaBudgetText, Is.EqualTo(initialQuota.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(harness.Groups.Groups[0].Name, Is.EqualTo(initialGroupName));
            Assert.That(harness.Settings.HasChanges, Is.True, "DiscardInvalidDrafts не должен затирать несвязанные правки SettingsPage");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Manual_refresh_preserves_input_and_keeps_notices_on_the_original_platform(bool switchPlatform)
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.AccountsStore.SaveAll(new()
        {
            UserId = "1001", Login = "bot", AccessToken = "old", RefreshToken = "refresh",
        }, new());
        var section = harness.AccountsSection;
        section.Load();
        var grant = section.Accounts.Single().Grants.Single();
        var gate = new TaskCompletionSource<PlatformTokenRefreshResult>();
        harness.TwitchLogin.RefreshHandler = (_, _, _, _) => gate.Task;
        var refreshing = grant.RefreshTokenCommand.ExecuteAsync(null);
        Assert.That(refreshing.IsCompleted, Is.False);
        grant.AccessTokenValue = switchPlatform ? "  " : "draft";
        if (switchPlatform)
        {
            section.SelectedPlatform = StreamingPlatform.YouTube;
        }

        harness.AccountsStore.SaveAll(new()
        {
            UserId = "1001", Login = "bot", AccessToken = "rotated", RefreshToken = "new-refresh",
        }, new());
        gate.SetResult(new(true, true, "Готово", StatusSeverity.Success));
        await refreshing;

        if (switchPlatform)
        {
            Assert.That(section.StatusNotice, Is.Null.Or.Empty);
            section.SelectedPlatform = StreamingPlatform.Twitch;
        }

        var restored = section.Accounts.Single().Grants.Single();
        Assert.That(restored.AccessTokenValue, Is.EqualTo(grant.AccessTokenValue));
        Assert.That(restored.RefreshTokenValue, Is.EqualTo("new-refresh"));
        Assert.That(restored.HasManualEdits, Is.True);
        Assert.That(restored.AccessTokenEditBase, Is.EqualTo("old"));
        Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("rotated"));
    }

    [Test]
    public async Task Validation_finishing_after_autosave_tick_rearms_save_for_new_input()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.AccountsStore.SaveAll(new()
        {
            UserId = "1001", Login = "bot", AccessToken = "old", RefreshToken = "refresh",
        }, new());
        var section = harness.AccountsSection;
        section.Load();
        var grant = section.Accounts.Single().Grants.Single();
        var login = new TwitchAccountLogin(harness.Manager, harness.AccountsStore, null, null, TimeProvider.System);
        harness.TwitchLogin.ManualEditHandler = login.SaveManualEdits;
        var gate = new TaskCompletionSource<PlatformTokenValidationResult>();
        harness.TwitchLogin.ValidateHandler = (_, _, _, _) => gate.Task;
        var validation = grant.ValidateTokenCommand.ExecuteAsync(null);
        Assert.That(validation.IsCompleted, Is.False);
        grant.AccessTokenValue = "new";
        var timer = harness.Dispatcher.Timers.Single(timer => timer.IsRunning);
        timer.Tick();
        Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("old"));

        gate.SetResult(new("Старый ответ", StatusSeverity.Success, IsValid: true));
        await validation;
        Assert.That(grant.ActionStatusText, Is.Not.EqualTo("Старый ответ"));
        Assert.That(timer.IsRunning, Is.True);
        timer.Tick();
        Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("new"));
        Assert.That(section.HasPendingManualEdits, Is.False);
    }

    [Test]
    public async Task PlatformAccounts_technical_mode_debounces_and_flushes_manual_edits_without_losing_on_switch()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.AccountsStore.SaveAll(
            new TwitchAccountSettings
            {
                Login = "bot_user",
                UserId = "1001",
                AccessToken = "old-access",
                RefreshToken = "old-refresh",
                StoredScopes = [.. TwitchScopes.BotRequired],
            },
            new());

        using var section = new PlatformAccountsSectionViewModel(
            harness.CatalogStore,
            harness.AccountsStore,
            harness.YouTubeAccountsStore,
            settingsManager: harness.Manager,
            youtubeSettingsStore: harness.YouTubeSettingsStore,
            uiDispatcher: harness.Dispatcher,
            manualEditDebounceDelay: TimeSpan.FromMilliseconds(250));
        section.SelectedPlatform = StreamingPlatform.Twitch;
        section.Load();

        var grant = section.Accounts.Single().Grants.Single();
        grant.AccessTokenValue = "new-access";
        grant.RefreshTokenValue = "new-refresh";
        grant.ScopesText = "chat:read chat:edit";

        Assert.Multiple(() =>
        {
            Assert.That(section.HasPendingManualEdits, Is.True);
            Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("old-access"));
        });

        section.SelectedPlatform = StreamingPlatform.YouTube;
        await Task.Yield();

        var savedBot = harness.AccountsStore.LoadBot();
        Assert.Multiple(() =>
        {
            Assert.That(section.HasPendingManualEdits, Is.False);
            Assert.That(savedBot.AccessToken, Is.EqualTo("new-access"));
            Assert.That(savedBot.RefreshToken, Is.EqualTo("new-refresh"));
            Assert.That(savedBot.Scopes, Is.EquivalentTo(new[] { "chat:read", "chat:edit" }));
        });

        section.SelectedPlatform = StreamingPlatform.Twitch;
        grant = section.Accounts.Single().Grants.Single();
        grant.AccessTokenValue = "   ";
        section.SelectedPlatform = StreamingPlatform.YouTube;
        await Task.Yield();
        Assert.That(section.HasPendingManualEdits, Is.True, "Невалидная ручная правка не должна теряться при смене площадки");

        section.SelectedPlatform = StreamingPlatform.Twitch;
        grant = section.Accounts.Single().Grants.Single();
        grant.AccessTokenValue = "final-access";
        await section.FlushManualEditsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(section.HasPendingManualEdits, Is.False);
            Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("final-access"));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task PlatformAccounts_keeps_manual_draft_after_write_failure(bool hidden, bool lockedFile)
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.AccountsStore.SaveAll(new()
        {
            UserId = "1001",
            Login = "bot",
            AccessToken = "old-access",
            RefreshToken = "old-refresh",
            StoredScopes = [.. TwitchScopes.BotRequired],
        }, new());
        var login = new TwitchAccountLogin(harness.Manager, harness.AccountsStore, null, null, TimeProvider.System);
        var writeAttempts = 0;
        var refuseWrite = !lockedFile;
        harness.TwitchLogin.ManualEditHandler = (role, context, edits) =>
        {
            writeAttempts++;
            return refuseWrite
                ? new(true, false, false, string.Empty, StatusSeverity.Success)
                : login.SaveManualEdits(role, context, edits);
        };
        var section = harness.AccountsSection;
        section.SelectedPlatform = StreamingPlatform.Twitch;
        section.Load();
        using (lockedFile ? File.Open(harness.AccountsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
        {
            var grant = section.Accounts.Single().Grants.Single();
            grant.AccessTokenValue = "new-access";
            grant.ScopesText = "chat:read chat:edit";
            if (hidden)
            {
                section.SelectedPlatform = StreamingPlatform.YouTube;
            }

            await section.FlushManualEditsAsync();

            Assert.That(writeAttempts, Is.Positive);
            Assert.That(section.HasPendingManualEdits, Is.True, "Сбой записи не должен снимать признак ручной правки");
            Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("old-access"));
            if (!hidden)
            {
                Assert.That(section.Accounts.Single().Grants.Single().AccessTokenValue, Is.EqualTo("new-access"));
            }
        }

        refuseWrite = false;
        await section.FlushManualEditsAsync();

        var saved = new AccountsStore(filePath: harness.AccountsFilePath).LoadBot();
        Assert.Multiple(() =>
        {
            Assert.That(section.HasPendingManualEdits, Is.False);
            Assert.That(saved.AccessToken, Is.EqualTo("new-access"));
            Assert.That(saved.Scopes, Is.EquivalentTo(new[] { "chat:read", "chat:edit" }));
        });
    }

    [TestCase(true, StatusSeverity.Success, false)]
    [TestCase(false, StatusSeverity.Error, false)]
    public async Task PlatformAccounts_CheckPlatformAccountsAsync_checks_twitch_required_and_optional_scopes(
        bool hasRequiredScopes,
        StatusSeverity expectedSeverity,
        bool includeOptional)
    {
        await using var harness = new TestHarness();
        harness.AccountsStore.SaveAll(
            new TwitchAccountSettings
            {
                Login = "bot_user",
                UserId = "1001",
                AccessToken = "bot-tok",
                RefreshToken = "bot-ref",
                StoredScopes = hasRequiredScopes ? [.. TwitchScopes.BotRequired] : ["chat:read"],
            },
            new());

        var granted = hasRequiredScopes
            ? (includeOptional ? [.. TwitchScopes.BotRequired, .. TwitchScopes.BotOptional] : TwitchScopes.BotRequired)
            : new[] { "chat:read" };

        harness.TwitchLogin.ValidateHandler = (_, _, _, _) => Task.FromResult(new PlatformTokenValidationResult(
            "Токен проверен",
            StatusSeverity.Success,
            IsValid: true,
            GrantedScopes: granted));

        harness.AccountsSection.SelectedPlatform = StreamingPlatform.Twitch;
        harness.AccountsSection.Load();

        var state = await harness.AccountsSection.CheckPlatformAccountsAsync(StreamingPlatform.Twitch, forceFullCheck: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.Severity, Is.EqualTo(expectedSeverity));
            if (hasRequiredScopes)
            {
                Assert.That(state.Details, Does.Contain("шёпот"));
            }
            else
            {
                Assert.That(state.Details, Does.Contain("не хватает обязательных прав"));
            }
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Accounts_tab_refreshes_rejected_or_all_roles_and_keeps_partial_results(bool manual, bool broadcasterFails)
    {
        await using var harness = new TestHarness(isHeadless: manual);
        harness.AccountsStore.SaveAll(
            new()
            {
                UserId = "1001", Login = "bot", AccessToken = "expired", RefreshToken = "bot-refresh",
                StoredScopes = [.. TwitchScopes.BotRequired, .. TwitchScopes.BotOptional],
            },
            new()
            {
                UserId = "1002", Login = "streamer", AccessToken = "streamer-valid", RefreshToken = "streamer-refresh",
                StoredScopes = [.. TwitchScopes.BroadcasterRequired],
            });

        var refreshes = new List<PlatformAuthRole>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.TwitchLogin.ValidateHandler = (role, token, _, _) =>
            Task.FromResult(token == "expired"
                ? new PlatformTokenValidationResult("Токен просрочен.", StatusSeverity.Error, false, IsRejected: true)
                : new PlatformTokenValidationResult("Токен проверен.", StatusSeverity.Success, true,
                    role == PlatformAuthRole.Bot
                        ? [.. TwitchScopes.BotRequired, .. TwitchScopes.BotOptional]
                        : [.. TwitchScopes.BroadcasterRequired]));
        harness.TwitchLogin.RefreshHandler = async (role, _, _, ct) =>
        {
            refreshes.Add(role);
            await continueRefresh.Task.WaitAsync(ct);
            if (role == PlatformAuthRole.Broadcaster && broadcasterFails)
            {
                return new(false, false, "Площадка временно недоступна.", StatusSeverity.Error);
            }

            var bot = harness.AccountsStore.LoadBot();
            var streamer = harness.AccountsStore.LoadBroadcaster();
            (role == PlatformAuthRole.Bot ? bot : streamer).AccessToken = $"updated-{role}";
            harness.AccountsStore.SaveAll(bot, streamer);
            return new(true, true, string.Empty, StatusSeverity.Success);
        };
        harness.Page.StepCheck.StateChanged += (_, _) =>
        {
            if (harness.Page.IsAccountsTabSelected
                && harness.Page.CurrentStepCheck.Kind is MultistreamStepCheckKind.Ready or MultistreamStepCheckKind.Warning)
            {
                finished.TrySetResult();
            }
        };

        harness.Page.OnEnter();
        harness.Page.SelectPlatformStep(MultistreamPlatformStep.Accounts);
        if (manual)
        {
            _ = harness.Page.RecheckCurrentStepCommand.ExecuteAsync(null);
        }

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(refreshes, Has.Count.EqualTo(1));
                if (!manual)
                {
                    Assert.That(refreshes[0], Is.EqualTo(PlatformAuthRole.Bot));
                }
                Assert.That(harness.Page.CurrentStepCheck.Total, Is.EqualTo(2));
                Assert.That(harness.Page.CurrentStepCheck.Details, Does.Contain("Обновляем"));
                Assert.That(harness.Page.CanEditCurrentStep, Is.False);
                Assert.That(harness.Page.RecheckCurrentStepCommand.CanExecute(null), Is.False);
            });
        }
        finally
        {
            continueRefresh.TrySetResult();
        }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(refreshes, Is.EquivalentTo(manual
                ? new[] { PlatformAuthRole.Bot, PlatformAuthRole.Broadcaster }
                : new[] { PlatformAuthRole.Bot }));
            Assert.That(harness.AccountsStore.LoadBot().AccessToken, Is.EqualTo("updated-Bot"));
            Assert.That(harness.AccountsStore.LoadBroadcaster().AccessToken, Is.EqualTo(
                manual && !broadcasterFails ? "updated-Broadcaster" : "streamer-valid"));
            Assert.That(harness.Page.CurrentStepCheck.Severity, Is.EqualTo(
                broadcasterFails ? StatusSeverity.Warning : StatusSeverity.Success));
            Assert.That(harness.Page.CanEditCurrentStep, Is.True);
            Assert.That(harness.Page.RecheckCurrentStepCommand.CanExecute(null), Is.True);
        });
    }

    [TestCase(StreamingPlatform.Twitch)]
    [TestCase(StreamingPlatform.YouTube)]
    public async Task Platform_settings_tab_owns_autostart_controls_and_saves_toggles(StreamingPlatform platform)
    {
        await using var harness = new TestHarness();
        harness.Page.SelectPlatform(harness.Page.Cards.Single(card => card.Status.Platform == platform));
        harness.Page.SelectPlatformStep(MultistreamPlatformStep.Settings);
        var lifecycle = harness.BotLifecycle.Platforms.Single(item => item.Platform == platform);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Page.IsPlatformSettingsTabSelected, Is.True);
            Assert.That(harness.Page.PlatformStepTabs.Last().Title, Is.EqualTo("4. Настройки"));
            Assert.That(harness.Page.PlatformSettings.Any(block => block.Key.StartsWith("stream/lifecycle/", StringComparison.Ordinal)), Is.False);
            Assert.That(harness.Page.PlatformLifecycleSettings.Select(block => block.Title), Is.EqualTo(new[] { "Автозапуск бота" }));
            Assert.That(harness.Page.HasCurrentStepCheck, Is.False);
        });

        lifecycle.AutoConnectOnStreamOnline = !lifecycle.AutoConnectOnStreamOnline;
        lifecycle.AutoDisconnectOnStreamOffline = !lifecycle.AutoDisconnectOnStreamOffline;
        await harness.Autosave.FlushAsync();
        var persisted = harness.PlatformLifecycleStore.Load().Platforms[platform];
        Assert.Multiple(() =>
        {
            Assert.That(persisted.AutoConnectOnStreamOnline, Is.EqualTo(lifecycle.AutoConnectOnStreamOnline));
            Assert.That(persisted.AutoDisconnectOnStreamOffline, Is.EqualTo(lifecycle.AutoDisconnectOnStreamOffline));
        });
    }

    [TestCase("UC_KNOWN", false, false)]
    [TestCase("UC_KNOWN", true, true)]
    [TestCase("", false, true)]
    public async Task PlatformAccounts_CheckPlatformAccountsAsync_youtube_uses_resolveIdentity_only_when_forced_or_missing_channel_id(
        string channelId,
        bool forceFullCheck,
        bool expectedResolveIdentity)
    {
        await using var harness = new TestHarness();
        var section = harness.AccountsSection;
        if (string.IsNullOrEmpty(channelId))
        {
            var directory = new StubYouTubeAccountDirectory(new YouTubeAccountSettings
            {
                ChannelId = string.Empty,
                ChannelTitle = "BotYT",
                AccessToken = "yt-tok",
                RefreshToken = "yt-ref",
                StoredScopes = [YouTubeScopes.ForceSsl],
            });
            section = new PlatformAccountsSectionViewModel(
                harness.CatalogStore,
                harness.AccountsStore,
                harness.YouTubeAccountsStore,
                accountDirectories: [directory],
                accountLogins: [harness.YouTubeLogin],
                uiDispatcher: harness.Dispatcher);
        }
        else
        {
            harness.YouTubeAccountsStore.SaveAll(
                "yt-secret",
                new YouTubeAccountSettings
                {
                    ChannelId = channelId,
                    ChannelTitle = "BotYT",
                    AccessToken = "yt-tok",
                    RefreshToken = "yt-ref",
                    StoredScopes = [YouTubeScopes.ForceSsl],
                },
                new());
        }

        bool? observedResolveIdentity = null;
        harness.YouTubeLogin.ValidateHandler = (_, _, resolveIdentity, _) =>
        {
            observedResolveIdentity = resolveIdentity;
            return Task.FromResult(new PlatformTokenValidationResult(
                "Токен YouTube действителен",
                StatusSeverity.Success,
                IsValid: true,
                GrantedScopes: [YouTubeScopes.ForceSsl]));
        };

        var state = await section.CheckPlatformAccountsAsync(StreamingPlatform.YouTube, forceFullCheck);

        Assert.Multiple(() =>
        {
            Assert.That(observedResolveIdentity, Is.EqualTo(expectedResolveIdentity));
            Assert.That(state.Severity, Is.EqualTo(StatusSeverity.Success));
        });

        if (!ReferenceEquals(section, harness.AccountsSection))
        {
            section.Dispose();
        }
    }

    [TestCase(ClientCredentialsValidationResult.Valid, StatusSeverity.Success)]
    [TestCase(ClientCredentialsValidationResult.Invalid, StatusSeverity.Error)]
    [TestCase(ClientCredentialsValidationResult.NetworkError, StatusSeverity.Warning)]
    public async Task StepCheck_step1_twitch_validates_credentials_caches_entry_and_rechecks_on_save_or_force(
        ClientCredentialsValidationResult validationResult,
        StatusSeverity expectedSeverity)
    {
        await using var harness = new TestHarness(isHeadless: false);
        harness.Manager.Mutate(s =>
        {
            s.Twitch.ClientId = "cid-1";
            s.Twitch.ClientSecret = "sec-1";
            s.Twitch.RedirectUri = "http://localhost:8080/callback";
        });

        var validateCalls = 0;
        harness.CredentialsValidator.Handler = (_, _, _) =>
        {
            validateCalls++;
            return Task.FromResult(validationResult);
        };

        harness.Page.OnEnter();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);

        Assert.Multiple(() =>
        {
            Assert.That(validateCalls, Is.EqualTo(1));
            Assert.That(harness.Page.CurrentStepCheck.Severity, Is.EqualTo(expectedSeverity));
            if (validationResult == ClientCredentialsValidationResult.Valid)
            {
                Assert.That(harness.Page.CurrentStepCheck.Details, Does.Contain("Client ID"));
                Assert.That(harness.Page.CurrentStepCheck.Details, Does.Contain("локально"));
                Assert.That(harness.Page.CurrentStepCheck.Details, Does.Not.Contain("Redirect URI прошли проверку Twitch"));
            }
        });

        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Accounts);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);
        Assert.That(validateCalls, Is.EqualTo(1), "Повторный вход с неизменным fingerprint должен попадать в сессионный кеш");

        await harness.Page.RecheckCurrentStepCommand.ExecuteAsync(null);
        Assert.That(validateCalls, Is.EqualTo(2), "Кнопка «Перепроверить» должна обходить сессионный кеш");

        harness.OAuth.ClientId = "cid-2";
        await harness.Autosave.FlushAsync();
        await Task.Yield();
        Assert.That(validateCalls, Is.GreaterThanOrEqualTo(3), "Валидное автосохранение должно сбрасывать кеш и запускать автопроверку");
    }

    [TestCase(false, false, StatusSeverity.Info, "YouTube выключен")]
    [TestCase(true, false, StatusSeverity.Success, "Доступ YouTube настроен")]
    [TestCase(true, true, StatusSeverity.Warning, "дневная квота исчерпана")]
    public async Task StepCheck_step1_youtube_handles_disabled_and_quota_status(
        bool enabled,
        bool exhausted,
        StatusSeverity expectedSeverity,
        string expectedTitlePart)
    {
        await using var harness = new TestHarness(isHeadless: false);
        harness.YouTubeSettingsStore.Save(new() { Enabled = enabled, ClientId = "yt-id" });
        harness.YouTubeAccountsStore.SaveAll("yt-sec", new(), new());
        harness.QuotaGovernor.Status = new(
            "proj",
            new DateOnly(2026, 12, 1),
            DateTimeOffset.UtcNow.AddHours(6),
            10000,
            exhausted ? 10000 : 1200,
            0,
            0,
            0,
            exhausted ? 0 : 8800,
            exhausted,
            YouTubeQuotaReliability.Reliable,
            true);

        harness.Page.OnEnter();
        harness.Page.OpenPlatform(StreamingPlatform.YouTube);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Page.CurrentStepCheck.Severity, Is.EqualTo(expectedSeverity));
            Assert.That(harness.Page.CurrentStepCheck.Title, Does.Contain(expectedTitlePart));
        });
    }

    [Test]
    public async Task StepCheck_headless_skips_auto_check_while_forced_recheck_runs_and_switch_cancels_inflight()
    {
        await using var headlessHarness = new TestHarness(isHeadless: true);
        headlessHarness.Manager.Mutate(s =>
        {
            s.Twitch.ClientId = "cid";
            s.Twitch.ClientSecret = "sec";
            s.Twitch.RedirectUri = "http://localhost:8080/callback";
        });
        var calls = 0;
        headlessHarness.CredentialsValidator.Handler = (_, _, _) =>
        {
            calls++;
            return Task.FromResult(ClientCredentialsValidationResult.Valid);
        };

        headlessHarness.Page.OnEnter();
        headlessHarness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await headlessHarness.Page.TriggerCurrentStepCheckAsync(force: false);
        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.Zero, "При App.IsHeadless фоновая автопроверка не должна выполняться");
            Assert.That(headlessHarness.Page.CurrentStepCheck.Kind, Is.EqualTo(MultistreamStepCheckKind.Idle));
        });

        await headlessHarness.Page.RecheckCurrentStepCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(headlessHarness.Page.CurrentStepCheck.Severity, Is.EqualTo(StatusSeverity.Success));
        });

        await using var cancelHarness = new TestHarness(isHeadless: false);
        cancelHarness.Manager.Mutate(s =>
        {
            s.Twitch.ClientId = "cid";
            s.Twitch.ClientSecret = "sec";
            s.Twitch.RedirectUri = "http://localhost:8080/callback";
        });

        var invocations = new List<(TaskCompletionSource Started, TaskCompletionSource<bool> Cancelled)>();
        cancelHarness.CredentialsValidator.Handler = async (_, _, ct) =>
        {
            var entry = (Started: new TaskCompletionSource(), Cancelled: new TaskCompletionSource<bool>());
            invocations.Add(entry);
            entry.Started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                entry.Cancelled.TrySetResult(false);
                return ClientCredentialsValidationResult.Valid;
            }
            catch (OperationCanceledException)
            {
                entry.Cancelled.TrySetResult(true);
                throw;
            }
        };

        cancelHarness.Page.OnEnter();
        cancelHarness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await Task.Yield();
        var countBeforeForced = invocations.Count;
        var checkTask = cancelHarness.Page.TriggerCurrentStepCheckAsync(force: true);
        Assert.That(invocations.Count, Is.GreaterThan(countBeforeForced));
        var activeInvocation = invocations[^1];
        await activeInvocation.Started.Task;
        Assert.That(activeInvocation.Cancelled.Task.IsCompleted, Is.False,
            "Активная проверка не должна быть отменена до ухода со страницы");
        await cancelHarness.Page.TryFlushBeforeLeaveAsync();
        await checkTask;

        Assert.That(await activeInvocation.Cancelled.Task, Is.True,
            "Уход со страницы должен отменять именно активную на момент ухода проверку шага");
    }

    [Test]
    public async Task PlatformAccounts_CheckPlatformAccountsAsync_rejects_token_belonging_to_different_account()
    {
        await using var harness = new TestHarness();
        harness.YouTubeAccountsStore.SaveAll(
            "yt-sec",
            new YouTubeAccountSettings
            {
                ChannelId = "UC_EXPECTED",
                ChannelTitle = "Channel A",
                AccessToken = "yt-tok",
                RefreshToken = "yt-ref",
                StoredScopes = [YouTubeScopes.ForceSsl],
            },
            new());

        harness.YouTubeLogin.ValidateHandler = (_, _, _, _) => Task.FromResult(new PlatformTokenValidationResult(
            "Токен действителен: Channel B.",
            StatusSeverity.Success,
            IsValid: true,
            GrantedScopes: [YouTubeScopes.ForceSsl],
            ResolvedAccountId: "UC_OTHER",
            ResolvedAccountName: "Channel B"));

        var state = await harness.AccountsSection.CheckPlatformAccountsAsync(StreamingPlatform.YouTube, forceFullCheck: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.Severity, Is.EqualTo(StatusSeverity.Error));
            Assert.That(state.Details, Does.Contain("другому аккаунту"));
            Assert.That(state.Details, Does.Not.Contain("Подключены:"));
        });
    }

    [TestCase(true, StatusSeverity.Warning)]
    [TestCase(false, StatusSeverity.Success)]
    public async Task PlatformAccounts_CheckPlatformAccountsAsync_treats_empty_granted_scopes_as_authoritative_and_null_as_fallback(
        bool returnEmptyArray,
        StatusSeverity expectedSeverity)
    {
        await using var harness = new TestHarness();
        harness.AccountsStore.SaveAll(
            new TwitchAccountSettings
            {
                Login = "bot_user",
                UserId = "1001",
                AccessToken = "bot-tok",
                RefreshToken = "bot-ref",
                StoredScopes = [.. TwitchScopes.BotRequired],
            },
            new());

        harness.TwitchLogin.ValidateHandler = (_, _, _, _) => Task.FromResult(new PlatformTokenValidationResult(
            "Токен проверен",
            StatusSeverity.Success,
            IsValid: true,
            GrantedScopes: returnEmptyArray ? Array.Empty<string>() : null,
            ResolvedAccountId: "1001",
            ResolvedAccountName: "bot_user"));

        var state = await harness.AccountsSection.CheckPlatformAccountsAsync(StreamingPlatform.Twitch, forceFullCheck: false);

        Assert.Multiple(() =>
        {
            Assert.That(state.Severity, Is.EqualTo(expectedSeverity));
            if (returnEmptyArray)
            {
                Assert.That(state.Details, Does.Contain("выданные права не подтверждены"));
                Assert.That(state.Details, Does.Not.Contain("Подключены:"));
            }
            else
            {
                Assert.That(state.Details, Does.Contain("Подключены:"));
            }
        });
    }

    [Test]
    public async Task Autosave_preserves_dirty_state_on_write_failure_retries_on_flush_and_discards_on_request()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.Page.OnEnter();
        var initialClientId = harness.Manager.Current.Twitch.ClientId;

        harness.OAuth.ClientId = "failed-write-cid";
        using (new FileStream(harness.SettingsFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var flushed = await harness.Autosave.FlushAsync();
            Assert.Multiple(() =>
            {
                Assert.That(flushed, Is.False);
                Assert.That(harness.Autosave.HasFailedWrites, Is.True);
                Assert.That(harness.Page.HasUnsavedChanges, Is.True);
                Assert.That(harness.Autosave.Status.Severity, Is.EqualTo(StatusSeverity.Error));
                Assert.That(harness.Manager.Current.Twitch.ClientId, Is.EqualTo(initialClientId));
            });
        }

        Assert.That(await harness.Autosave.FlushAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(harness.Autosave.HasFailedWrites, Is.False);
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(harness.Manager.Current.Twitch.ClientId, Is.EqualTo("failed-write-cid"));
        });

        harness.OAuth.ClientId = "discard-failed-cid";
        using (new FileStream(harness.SettingsFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.That(await harness.Autosave.FlushAsync(), Is.False);
            Assert.That(harness.Autosave.HasFailedWrites, Is.True);
        }

        harness.Page.DiscardUnsavedChanges();
        Assert.Multiple(() =>
        {
            Assert.That(harness.Autosave.HasFailedWrites, Is.False);
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(harness.OAuth.ClientId, Is.EqualTo("failed-write-cid"));
        });
    }

    [Test]
    public async Task Autosave_youtube_prevents_partial_write_and_rolls_back_settings_when_secret_write_fails()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.YouTubeSettingsStore.Save(new() { Enabled = true, ClientId = "old-yt-id" });
        harness.YouTubeAccountsStore.SaveAll("old-yt-secret", new(), new());
        harness.Page.OnEnter();

        harness.YouTube.ClientId = "new-yt-id";
        harness.YouTube.ClientSecret = "new-yt-secret";

        using (new FileStream(harness.YouTubeSettingsFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.That(await harness.Autosave.FlushAsync(), Is.False);
            Assert.Multiple(() =>
            {
                Assert.That(harness.YouTubeSettingsStore.Load().ClientId, Is.EqualTo("old-yt-id"));
                Assert.That(harness.YouTubeAccountsStore.LoadClientSecret(), Is.EqualTo("old-yt-secret"));
                Assert.That(harness.Autosave.HasFailedWrites, Is.True);
            });
        }

        using (new FileStream(harness.YouTubeAccountsFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.That(await harness.Autosave.FlushAsync(), Is.False);
            Assert.Multiple(() =>
            {
                Assert.That(harness.YouTubeSettingsStore.Load().ClientId, Is.EqualTo("old-yt-id"),
                    "При отказе записи секрета настройки YouTube должны откатываться к прежнему ClientId");
                Assert.That(harness.YouTubeAccountsStore.LoadClientSecret(), Is.EqualTo("old-yt-secret"));
                Assert.That(harness.Autosave.HasFailedWrites, Is.True);
            });
        }

        Assert.That(await harness.Autosave.FlushAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(harness.YouTubeSettingsStore.Load().ClientId, Is.EqualTo("new-yt-id"));
            Assert.That(harness.YouTubeAccountsStore.LoadClientSecret(), Is.EqualTo("new-yt-secret"));
            Assert.That(harness.Autosave.HasFailedWrites, Is.False);
        });
    }

    [Test]
    public async Task Autosave_twitch_chat_saves_independently_of_invalid_redirect_uri()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.Page.OnEnter();
        var initialRedirect = harness.Manager.Current.Twitch.RedirectUri;

        harness.OAuth.RedirectUri = "not-a-uri";
        harness.Basic.FetchRecentMessages = true;
        harness.Basic.ChatDisplayAccount = PlatformAuthRole.Broadcaster;

        var flushed = await harness.Autosave.FlushAsync();

        Assert.Multiple(() =>
        {
            Assert.That(flushed, Is.False);
            Assert.That(harness.Autosave.HasInvalidDrafts, Is.True);
            Assert.That(harness.Manager.Current.Twitch.RedirectUri, Is.EqualTo(initialRedirect));
            Assert.That(harness.Manager.Current.Twitch.FetchRecentMessages, Is.True);
            Assert.That(harness.Manager.Current.Twitch.ChatDisplayAccount, Is.EqualTo(PlatformAuthRole.Broadcaster));
        });

        harness.Autosave.DiscardInvalidDrafts();

        Assert.Multiple(() =>
        {
            Assert.That(harness.OAuth.RedirectUri, Is.EqualTo(initialRedirect));
            Assert.That(harness.Basic.FetchRecentMessages, Is.True);
            Assert.That(harness.Basic.ChatDisplayAccount, Is.EqualTo(PlatformAuthRole.Broadcaster));
            Assert.That(harness.Settings.HasChanges, Is.False);
        });
    }

    [Test]
    public async Task StepCheck_on_enter_invalidates_twitch_cache_while_preserving_youtube_session_cache()
    {
        await using var harness = new TestHarness(isHeadless: false);
        harness.Manager.Mutate(s =>
        {
            s.Twitch.ClientId = "cid";
            s.Twitch.ClientSecret = "sec";
            s.Twitch.RedirectUri = "http://localhost:8080/callback";
        });
        harness.YouTubeSettingsStore.Save(new() { Enabled = true, ClientId = "yt-id" });
        harness.YouTubeAccountsStore.SaveAll(
            "yt-sec",
            new YouTubeAccountSettings
            {
                ChannelId = "UC_BOT",
                ChannelTitle = "BotYT",
                AccessToken = "yt-tok",
                RefreshToken = "yt-ref",
                StoredScopes = [YouTubeScopes.ForceSsl],
            },
            new());

        var twitchCalls = 0;
        var ytCalls = 0;
        harness.CredentialsValidator.Handler = (_, _, _) =>
        {
            twitchCalls++;
            return Task.FromResult(ClientCredentialsValidationResult.Valid);
        };
        harness.YouTubeLogin.ValidateHandler = (_, _, _, _) =>
        {
            ytCalls++;
            return Task.FromResult(new PlatformTokenValidationResult(
                "OK", StatusSeverity.Success, IsValid: true, GrantedScopes: [YouTubeScopes.ForceSsl], ResolvedAccountId: "UC_BOT"));
        };

        harness.Page.OnEnter();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);
        Assert.That(twitchCalls, Is.EqualTo(1));

        harness.Page.OpenPlatform(StreamingPlatform.YouTube);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Accounts);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);
        Assert.That(ytCalls, Is.EqualTo(1));

        await harness.Page.TryFlushBeforeLeaveAsync();
        harness.Page.OpenPlatform(StreamingPlatform.Twitch);
        harness.Page.OnEnter();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);
        Assert.That(twitchCalls, Is.EqualTo(2), "Повторный вход на страницу должен заново проверять Twitch");

        harness.Page.OpenPlatform(StreamingPlatform.YouTube);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Accounts);
        await harness.Page.TriggerCurrentStepCheckAsync(force: false);
        Assert.That(ytCalls, Is.EqualTo(1), "Повторный вход на страницу должен сохранять сессионный кеш YouTube ради квоты");

        await harness.Page.RecheckCurrentStepCommand.ExecuteAsync(null);
        Assert.That(ytCalls, Is.EqualTo(2), "Принудительное «Перепроверить» должно сбрасывать сессионный кеш YouTube");
    }

    [Test]
    public async Task Autosave_platform_lifecycle_fails_when_settings_manager_sync_fails()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.Page.OnEnter();
        var twitchItem = harness.BotLifecycle.Platforms.Single(p => p.Platform == StreamingPlatform.Twitch);

        using (new FileStream(harness.SettingsFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            twitchItem.AutoConnectOnStreamOnline = true;
            await Task.Yield();
            Assert.Multiple(() =>
            {
                Assert.That(harness.Autosave.HasFailedWrites, Is.True);
                Assert.That(harness.Page.HasUnsavedChanges, Is.True);
                Assert.That(harness.Autosave.Status.Severity, Is.EqualTo(StatusSeverity.Error));
                Assert.That(harness.Autosave.Status.Text, Does.Not.Contain("Сохранено автоматически"));
            });
        }

        Assert.That(await harness.Autosave.FlushAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(harness.Autosave.HasFailedWrites, Is.False);
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(harness.Autosave.Status.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(harness.Manager.Current.Twitch.BotLifecycleAutomation.AutoConnectOnStreamOnline, Is.True);
        });
    }
}

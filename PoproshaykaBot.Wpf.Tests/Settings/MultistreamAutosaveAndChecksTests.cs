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

    [Test]
    public async Task ChannelCatalog_persists_unrelated_edits_when_role_needs_verification_and_debounces_text_fields()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.YouTubeAccountsStore.SaveAll(
            "yt-secret",
            new YouTubeAccountSettings { ChannelId = "UC_BOT", ChannelTitle = "BotYT", AccessToken = "tok", RefreshToken = "ref" },
            new());
        harness.CatalogStore.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC_1",
                    DisplayName = "Старое имя",
                    Handle = "@old",
                    IsConfigured = true,
                    MonitoringEnabled = true,
                    BotAccountId = "UC_BOT",
                    BotContextId = AuthContextIds.Default,
                    BotVerifiedSubjectId = "",
                },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_1" }],
        });

        harness.Catalog.SelectedPlatform = StreamingPlatform.YouTube;
        harness.Catalog.Load();

        var item = harness.Catalog.VisibleChannels.Single();
        Assert.That(item.Roles[0].NeedsVerification, Is.True);

        item.MonitoringEnabled = false;
        Assert.That(harness.CatalogStore.FindEntry(new(StreamingPlatform.YouTube, "UC_1"))!.MonitoringEnabled, Is.False,
            "Несвязанная правка должна сохраняться, даже если роль требует проверки");

        item.DisplayName = "Новое имя";
        item.Handle = "@new";
        item.ObsOutputName = "YouTube Main";
        Assert.Multiple(() =>
        {
            Assert.That(harness.Catalog.HasPendingEdits, Is.True);
            Assert.That(harness.CatalogStore.FindEntry(new(StreamingPlatform.YouTube, "UC_1"))!.DisplayName, Is.EqualTo("Старое имя"));
        });

        harness.Catalog.FlushPendingEdits();
        var saved = harness.CatalogStore.FindEntry(new(StreamingPlatform.YouTube, "UC_1"))!;
        Assert.Multiple(() =>
        {
            Assert.That(harness.Catalog.HasPendingEdits, Is.False);
            Assert.That(saved.DisplayName, Is.EqualTo("Новое имя"));
            Assert.That(saved.Handle, Is.EqualTo("@new"));
            Assert.That(saved.ObsOutputName, Is.EqualTo("YouTube Main"));
        });
    }

    [TestCase(false, true, 0)]
    [TestCase(true, true, 1)]
    [TestCase(true, false, 1)]
    public async Task ChannelCatalog_rechecks_saved_youtube_role_only_when_forced_and_keeps_page_clean(
        bool force,
        bool allowed,
        int expectedVerifyCalls)
    {
        await using var harness = new TestHarness();
        harness.YouTubeAccountsStore.SaveAll(
            "yt-secret",
            new YouTubeAccountSettings { ChannelId = "UC_BOT", ChannelTitle = "BotYT", AccessToken = "tok", RefreshToken = "ref" },
            new());
        harness.CatalogStore.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC_1",
                    DisplayName = "Main",
                    IsConfigured = true,
                    BotAccountId = "UC_BOT",
                    BotContextId = AuthContextIds.Default,
                    BotVerifiedSubjectId = "UC_BOT",
                },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_1" }],
        });

        var verifyCalls = 0;
        harness.YouTubeAdapter.VerifyHandler = (_, _, _) =>
        {
            verifyCalls++;
            return allowed ? new(true, "UC_BOT") : new(false, null, "Проверка доступа не удалась.");
        };

        harness.Catalog.SelectedPlatform = StreamingPlatform.YouTube;
        harness.Catalog.Load();

        var state = await harness.Catalog.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force);
        var canLeave = await harness.Page.TrySaveUnsavedChangesAsync();
        var role = harness.Catalog.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Bot);

        Assert.Multiple(() =>
        {
            Assert.That(verifyCalls, Is.EqualTo(expectedVerifyCalls));
            Assert.That(state.Severity, Is.EqualTo(allowed ? StatusSeverity.Success : StatusSeverity.Error));
            Assert.That(role.NeedsVerification, Is.EqualTo(!allowed));
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(canLeave, Is.True);
            Assert.That(harness.CatalogStore.FindEntry(new(StreamingPlatform.YouTube, "UC_1"))?.BotVerifiedSubjectId,
                Is.EqualTo("UC_BOT"));
        });
    }

    [Test]
    public async Task Cancelled_channel_check_cannot_end_a_new_check_for_the_same_role()
    {
        await using var harness = new TestHarness();
        harness.YouTubeAccountsStore.SaveAll(
            "yt-secret",
            new YouTubeAccountSettings { ChannelId = "UC_BOT", ChannelTitle = "BotYT", AccessToken = "tok", RefreshToken = "ref" },
            new());
        harness.CatalogStore.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC_1",
                    DisplayName = "Main",
                    IsConfigured = true,
                    BotAccountId = "UC_BOT",
                    BotContextId = AuthContextIds.Default,
                },
            ],
        });
        harness.Catalog.SelectedPlatform = StreamingPlatform.YouTube;
        harness.Catalog.Load();
        var role = harness.Catalog.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Bot);
        var older = new TaskCompletionSource<ChannelAccessVerification>();
        var newer = new TaskCompletionSource<ChannelAccessVerification>();
        harness.YouTubeAdapter.AsyncVerifyHandler = (_, _, _, _) => older.Task;

        using var cts = new CancellationTokenSource();
        var cancelled = harness.Catalog.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force: true, ct: cts.Token);
        await cts.CancelAsync();
        harness.YouTubeAdapter.AsyncVerifyHandler = (_, _, _, _) => newer.Task;
        var active = harness.Catalog.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force: true);

        older.SetResult(new(false, null, "Устаревший ответ"));
        Assert.CatchAsync<OperationCanceledException>(async () => await cancelled);
        Assert.That(role.IsBusy, Is.True);
        Assert.That(role.Status, Is.EqualTo("Проверяем доступ…"));

        newer.SetResult(new(true, "UC_BOT"));
        var result = await active;
        Assert.That(result.Severity, Is.EqualTo(StatusSeverity.Success));
        Assert.That(role.IsBusy, Is.False);
        Assert.That(role.NeedsVerification, Is.False);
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

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Catalog_write_failure_keeps_page_dirty_until_saved_or_discarded(bool discard, bool immediate)
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        var channelKey = new ChannelKey(StreamingPlatform.Twitch, "2002");
        harness.CatalogStore.Save(new()
        {
            Channels = [new()
            {
                Platform = channelKey.Platform,
                ChannelId = channelKey.ChannelId,
                DisplayName = "Main",
                MonitoringEnabled = true,
                IsConfigured = true,
            }],
        });
        harness.Page.OnEnter();
        var item = harness.Catalog.VisibleChannels.Single();

        using (File.Open(harness.CatalogFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (immediate)
            {
                item.MonitoringEnabled = false;
            }
            else
            {
                item.DisplayName = "Renamed";
                harness.Catalog.FlushPendingEdits();
            }

            Assert.That(harness.Page.HasUnsavedChanges, Is.True, "Сбой записи каталога должен оставить страницу несохранённой");
            Assert.That(await harness.Page.TrySaveUnsavedChangesAsync(), Is.False);
            Assert.That(harness.Page.HasUnsavedChanges, Is.True);
        }

        if (discard)
        {
            harness.Page.DiscardUnsavedChanges();
        }
        else
        {
            Assert.That(await harness.Page.TrySaveUnsavedChangesAsync(), Is.True);
        }

        var saved = new ChannelCatalogStore(filePath: harness.CatalogFilePath).FindEntry(channelKey)!;
        Assert.Multiple(() =>
        {
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(harness.Catalog.VisibleChannels.Single().DisplayName, Is.EqualTo(saved.DisplayName));
            Assert.That(saved.DisplayName, Is.EqualTo(discard || immediate ? "Main" : "Renamed"));
            Assert.That(saved.MonitoringEnabled, Is.EqualTo(!immediate));
        });
    }

    [Test]
    public async Task Catalog_pending_unverified_role_keeps_page_dirty_until_discarded()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250));
        harness.AccountsStore.SaveAll(
            new TwitchAccountSettings { Login = "bot1", UserId = "1001", AccessToken = "t1", RefreshToken = "r1", StoredScopes = [.. TwitchScopes.BotRequired] },
            new TwitchAccountSettings { Login = "broadcaster1", UserId = "2002", AccessToken = "t2", RefreshToken = "r2", StoredScopes = [.. TwitchScopes.BroadcasterRequired] });
        harness.CatalogStore.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.Twitch,
                    ChannelId = "2002",
                    DisplayName = "Main",
                    IsConfigured = true,
                    BotAccountId = "1001",
                    BotContextId = AuthContextIds.Default,
                    BotVerifiedSubjectId = "1001",
                },
            ],
            Platforms = [new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = "2002" }],
        });

        harness.Page.OnEnter();
        var item = harness.Catalog.VisibleChannels.Single();
        var botRole = item.Roles.Single(r => r.Role == PlatformAuthRole.Bot);
        botRole.Assign("2002", AuthContextIds.Default, hasRoleGrant: true);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Catalog.HasPendingRoleVerification, Is.True);
            Assert.That(harness.Page.HasUnsavedChanges, Is.True);
            Assert.That(harness.CatalogStore.FindEntry(new(StreamingPlatform.Twitch, "2002"))?.BotAccountId, Is.EqualTo("1001"));
        });

        harness.Page.DiscardUnsavedChanges();
        var reloadedBotRole = harness.Catalog.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Bot);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Catalog.HasPendingRoleVerification, Is.False);
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(reloadedBotRole.AccountId, Is.EqualTo("1001"));
            Assert.That(reloadedBotRole.NeedsVerification, Is.False);
        });
    }

    [Test]
    public async Task Leave_flush_cancels_active_check_and_suppresses_new_network_check_on_flush_save()
    {
        await using var harness = new TestHarness(debounceDelay: TimeSpan.FromMilliseconds(250), isHeadless: false);
        harness.Manager.Mutate(s =>
        {
            s.Twitch.ClientId = "cid-initial";
            s.Twitch.ClientSecret = "sec-initial";
            s.Twitch.RedirectUri = "http://localhost:8080/callback";
        });

        var validateCalls = 0;
        harness.CredentialsValidator.Handler = (_, _, _) =>
        {
            validateCalls++;
            return Task.FromResult(ClientCredentialsValidationResult.Valid);
        };

        harness.Page.OnEnter();
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Access);
        await Task.Yield();
        var callsBeforeEdit = validateCalls;

        harness.OAuth.ClientId = "cid-edited-before-leave";
        await harness.Page.TryFlushBeforeLeaveAsync();
        await Task.Yield();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Manager.Current.Twitch.ClientId, Is.EqualTo("cid-edited-before-leave"));
            Assert.That(validateCalls, Is.EqualTo(callsBeforeEdit),
                "Сброс несохранённых правок при уходе не должен запускать новую сетевую проверку");
        });
    }

    [Test]
    public async Task ChannelCatalog_cancelled_role_verification_ignores_late_adapter_result()
    {
        await using var harness = new TestHarness(isHeadless: false);
        harness.YouTubeAccountsStore.SaveAll(
            "yt-sec",
            new YouTubeAccountSettings { ChannelId = "UC_BOT", ChannelTitle = "BotYT", AccessToken = "tok", RefreshToken = "ref" },
            new());
        harness.CatalogStore.Save(new()
        {
            Channels =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube,
                    ChannelId = "UC_1",
                    DisplayName = "Main",
                    IsConfigured = true,
                    BotAccountId = "UC_BOT",
                    BotContextId = AuthContextIds.Default,
                    BotVerifiedSubjectId = "",
                },
            ],
            Platforms = [new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_1" }],
        });

        var started = new TaskCompletionSource();
        var gate = new TaskCompletionSource<ChannelAccessVerification>();
        harness.YouTubeAdapter.AsyncVerifyHandler = (_, _, _, _) =>
        {
            started.TrySetResult();
            return gate.Task;
        };

        harness.Page.OnEnter();
        harness.Page.OpenPlatform(StreamingPlatform.YouTube);
        harness.Page.SelectPlatformStepCommand.Execute(MultistreamPlatformStep.Channels);
        var checkTask = harness.Page.TriggerCurrentStepCheckAsync(force: true);
        await started.Task;

        harness.Page.StepCheck.CancelActiveCheck();
        gate.SetResult(new(true, "UC_BOT"));
        await checkTask;

        var savedEntry = harness.CatalogStore.FindEntry(new(StreamingPlatform.YouTube, "UC_1"))!;
        Assert.Multiple(() =>
        {
            Assert.That(savedEntry.BotVerifiedSubjectId, Is.Null.Or.Empty,
                "Запоздалый ответ отменённой проверки не должен сохранять подтверждение роли");
            Assert.That(harness.Catalog.VisibleChannels.Single().Roles[0].NeedsVerification, Is.True);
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

    private sealed class TestHarness : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("poproshayka-ms-tests-");
        private readonly BotConnectionManager _connection;

        public TestHarness(TimeSpan? debounceDelay = null, bool isHeadless = true)
        {
            var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
            var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube");
            var registry = new ChatPlatformRegistry([twitch, youtube]);
            var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
            var dispatcher = new ManualUiDispatcher();
            var dialogs = DispatchProxy.Create<IDialogService, InertProxy>();
            var launcher = DispatchProxy.Create<IShellLauncher, InertProxy>();

            Dispatcher = dispatcher;
            Manager = new(NullLogger<SettingsManager>.Instance, Path.Combine(_root.FullName, "settings.json"));
            CatalogStore = new(filePath: Path.Combine(_root.FullName, "channels.json"));
            AccountsStore = new(filePath: Path.Combine(_root.FullName, "accounts.json"));
            YouTubeSettingsStore = new(filePath: Path.Combine(_root.FullName, "youtube.json"));
            YouTubeAccountsStore = new(filePath: Path.Combine(_root.FullName, "youtube-accounts.json"));
            PlatformLifecycleStore = new(filePath: Path.Combine(_root.FullName, "platform-lifecycle.json"));

            TwitchLogin = new StubAccountLogin(StreamingPlatform.Twitch);
            YouTubeLogin = new StubAccountLogin(StreamingPlatform.YouTube);
            YouTubeAdapter = new StubChannelAdapter(StreamingPlatform.YouTube, () => YouTubeAccountsStore.ListAccounts());
            var twitchAdapter = new StubChannelAdapter(StreamingPlatform.Twitch, () => AccountsStore.ListAccounts());

            Basic = new();
            RateLimiting = new();
            OAuth = new(
                DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
                AccountsStore,
                dialogs,
                launcher,
                DispatchProxy.Create<IEmbeddedTwitchAuthDialog, InertProxy>(),
                dispatcher,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            YouTube = new(
                DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
                launcher,
                dialogs,
                dispatcher,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            BotLifecycle = new(registry);
            Catalog = new(
                CatalogStore,
                [twitchAdapter, YouTubeAdapter],
                AccountsStore,
                YouTubeAccountsStore,
                twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
                youtubeOAuth: DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
                settingsManager: Manager,
                youtubeSettingsStore: YouTubeSettingsStore,
                shellLauncher: launcher,
                platformRegistry: registry,
                uiDispatcher: dispatcher,
                textEditDebounceDelay: debounceDelay);
            Groups = new(CatalogStore, new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance));
            AccountsSection = new(
                CatalogStore,
                AccountsStore,
                YouTubeAccountsStore,
                twitchOAuth: DispatchProxy.Create<ITwitchOAuthService, InertProxy>(),
                youtubeOAuth: DispatchProxy.Create<IYouTubeOAuthService, InertProxy>(),
                settingsManager: Manager,
                youtubeSettingsStore: YouTubeSettingsStore,
                shellLauncher: launcher,
                dialogService: dialogs,
                accountLogins: [TwitchLogin, YouTubeLogin],
                eventBus: bus,
                platformRegistry: registry,
                uiDispatcher: dispatcher,
                manualEditDebounceDelay: debounceDelay);

            var server = new KestrelHttpServer(null!, Manager, [], NullLogger<KestrelHttpServer>.Instance, NullLoggerFactory.Instance);
            Settings = new(
                [
                    new BasicSettingsSectionContributor(Basic, RateLimiting, new(), Manager, new StubTargetChannelProvider()),
                    new TwitchConnectionSettingsContributor(OAuth, AccountsStore, Manager, NullLogger<TwitchConnectionSettingsContributor>.Instance),
                    new YouTubeConnectionSettingsContributor(YouTube, YouTubeSettingsStore, YouTubeAccountsStore),
                    new StreamSettingsSectionContributor(
                        new(),
                        BotLifecycle,
                        new(new(filePath: Path.Combine(_root.FullName, "polls.json")), TimeProvider.System),
                        PlatformLifecycleStore),
                    new ChannelsSettingsSectionContributor(Catalog, Groups, CatalogStore),
                ],
                Manager,
                server,
                bus,
                NullLogger<SettingsPageViewModel>.Instance,
                dialogs,
                new MemorySettings(),
                platformRegistry: registry);

            _connection = new(new AppHost([], NullLogger<AppHost>.Instance), [], null, bus, NullLogger<BotConnectionManager>.Instance);
            Status = new(registry, CatalogStore, _connection, new PlatformAuthRegistry([]), [], bus, dispatcher, YouTubeSettingsStore);
            CredentialsValidator = new StubCredentialsValidator();
            QuotaGovernor = new StubQuotaGovernor();

            Page = new(
                Settings,
                Status,
                [new YouTubeMultistreamPlatformControls(Settings)],
                AccountsSection,
                YouTubeSettingsStore,
                CatalogStore,
                AccountsStore,
                YouTubeAccountsStore,
                PlatformLifecycleStore,
                new StubTargetChannelProvider(),
                CredentialsValidator,
                QuotaGovernor,
                dispatcher,
                TimeProvider.System,
                NullLoggerFactory.Instance,
                debounceDelay,
                () => isHeadless);
        }

        public ManualUiDispatcher Dispatcher { get; }
        public string SettingsFilePath => Path.Combine(_root.FullName, "settings.json");
        public string CatalogFilePath => Path.Combine(_root.FullName, "channels.json");
        public string AccountsFilePath => Path.Combine(_root.FullName, "accounts.json");
        public string YouTubeSettingsFilePath => Path.Combine(_root.FullName, "youtube.json");
        public string YouTubeAccountsFilePath => Path.Combine(_root.FullName, "youtube-accounts.json");
        public SettingsManager Manager { get; }
        public ChannelCatalogStore CatalogStore { get; }
        public AccountsStore AccountsStore { get; }
        public YouTubeSettingsStore YouTubeSettingsStore { get; }
        public YouTubeAccountsStore YouTubeAccountsStore { get; }
        public PlatformLifecycleSettingsStore PlatformLifecycleStore { get; }
        public BasicSettingsSectionViewModel Basic { get; }
        public RateLimitingSettingsViewModel RateLimiting { get; }
        public OAuthSettingsViewModel OAuth { get; }
        public YouTubeSettingsSectionViewModel YouTube { get; }
        public BotLifecycleAutomationSectionViewModel BotLifecycle { get; }
        public ChannelCatalogSettingsSectionViewModel Catalog { get; }
        public ChannelGroupsSettingsSectionViewModel Groups { get; }
        public PlatformAccountsSectionViewModel AccountsSection { get; }
        public SettingsPageViewModel Settings { get; }
        public MultistreamTileViewModel Status { get; }
        public MultistreamPageViewModel Page { get; }
        public MultistreamAutosaveCoordinator Autosave => Page.Autosave;
        public StubAccountLogin TwitchLogin { get; }
        public StubAccountLogin YouTubeLogin { get; }
        public StubChannelAdapter YouTubeAdapter { get; }
        public StubCredentialsValidator CredentialsValidator { get; }
        public StubQuotaGovernor QuotaGovernor { get; }

        public async ValueTask DisposeAsync()
        {
            Page.Dispose();
            AccountsSection.Dispose();
            Status.Dispose();
            Settings.Dispose();
            await _connection.DisposeAsync();
            _root.Delete(recursive: true);
        }
    }

    private sealed class StubAccountLogin(StreamingPlatform platform) : IPlatformAccountLogin
    {
        public StreamingPlatform Platform => platform;
        public bool CanAuthorize => true;
        public bool SupportsEmbeddedBrowser => false;
        public bool SupportsTokenValidation => true;
        public bool SupportsEditableScopes => true;

        public Func<PlatformAuthRole, string, bool, CancellationToken, Task<PlatformTokenValidationResult>>? ValidateHandler { get; set; }
        public Func<PlatformAuthRole, string, string, CancellationToken, Task<PlatformTokenRefreshResult>>? RefreshHandler { get; set; }
        public Func<PlatformAuthRole, string, PlatformManualTokenEdits, PlatformManualEditResult>? ManualEditHandler { get; set; }

        public Task<PlatformAccountLoginResult> AuthorizeAsync(PlatformAccountLoginRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PlatformAccountLoginResult("OK", StatusSeverity.Success, []));

        public Task<PlatformTokenValidationResult> ValidateTokenAsync(
            PlatformAuthRole role,
            string accessToken,
            bool resolveIdentity,
            CancellationToken ct = default) =>
            ValidateHandler is not null
                ? ValidateHandler(role, accessToken, resolveIdentity, ct)
                : Task.FromResult(new PlatformTokenValidationResult("OK", StatusSeverity.Success, true));

        public PlatformManualEditResult SaveManualEdits(
            PlatformAuthRole role,
            string contextId,
            PlatformManualTokenEdits edits) =>
            ManualEditHandler?.Invoke(role, contextId, edits)
            ?? new(true, true, false, "Сохранено", StatusSeverity.Success);

        public Task<PlatformTokenRefreshResult> RefreshTokenAsync(
            PlatformAuthRole role,
            string contextId,
            string refreshToken,
            CancellationToken ct = default) =>
            RefreshHandler?.Invoke(role, contextId, refreshToken, ct)
            ?? Task.FromResult(new PlatformTokenRefreshResult(false, false, "Обновление недоступно.", StatusSeverity.Info));
    }

    private sealed class StubChannelAdapter(
        StreamingPlatform platform,
        Func<IReadOnlyList<PlatformAccount>> listAccounts) : IPlatformChannelAdapter
    {
        public StreamingPlatform Platform => platform;
        public PlatformCapabilities Capabilities => PlatformCapabilities.MultiChannelMonitoring | PlatformCapabilities.BackgroundStreamMonitoring;
        public Func<ChannelKey, PlatformAuthRole, string, ChannelAccessVerification>? VerifyHandler { get; set; }
        public Func<ChannelKey, PlatformAuthRole, string, CancellationToken, Task<ChannelAccessVerification>>? AsyncVerifyHandler { get; set; }

        public IReadOnlyList<PlatformAccount> ListAccounts() => listAccounts();
        public Task<ResolvedChannelIdentity?> ResolveChannelIdentityAsync(string rawInput, string? preferredContextId, CancellationToken cancellationToken) =>
            Task.FromResult<ResolvedChannelIdentity?>(null);

        public Task<ChannelAccessVerification> VerifyChannelAccessAsync(ChannelKey channel, PlatformAuthRole role, string contextId, CancellationToken cancellationToken) =>
            AsyncVerifyHandler is not null
                ? AsyncVerifyHandler(channel, role, contextId, cancellationToken)
                : Task.FromResult(VerifyHandler is not null ? VerifyHandler(channel, role, contextId) : new ChannelAccessVerification(true, "UC_BOT"));

        public Task<ChannelLiveProbeResult> ProbeChannelLiveAsync(ChannelCatalogEntry channel, CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelLiveProbeResult(false, false, null));
    }

    private sealed class StubCredentialsValidator : IClientCredentialsValidator
    {
        public Func<string, string, CancellationToken, Task<ClientCredentialsValidationResult>>? Handler { get; set; }

        public Task<ClientCredentialsValidationResult> ValidateAsync(string clientId, string clientSecret, CancellationToken cancellationToken) =>
            Handler is not null ? Handler(clientId, clientSecret, cancellationToken) : Task.FromResult(ClientCredentialsValidationResult.Valid);
    }

    private sealed class StubQuotaGovernor : IYouTubeQuotaGovernor
    {
        public YouTubeQuotaStatus Status { get; set; } = new(
            "proj",
            new DateOnly(2026, 12, 1),
            DateTimeOffset.UtcNow.AddHours(6),
            10000,
            0,
            0,
            0,
            0,
            10000,
            false,
            YouTubeQuotaReliability.Reliable,
            true);

        public bool CanAfford(YouTubeQuotaPriority priority, int cost) => true;
        public bool TryReserve(PlatformAuthRole role, YouTubeQuotaPriority priority, int cost, out YouTubeQuotaLease lease, YouTubeQuotaCategory category = YouTubeQuotaCategory.Other)
        {
            lease = default!;
            return true;
        }
        public void MarkExhaustedFromServer(PlatformAuthRole role) { }
        public YouTubeQuotaStatus CaptureDiagnostics() => Status;
    }

    private sealed class StubPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.MultiChannelMonitoring | PlatformCapabilities.BackgroundStreamMonitoring;
        public bool IsEnabled => true;
        public bool IsConnected => false;
        public IStreamStatus StreamStatus { get; } = new StubStreamStatus();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
    }

    private sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Offline;
        public StreamInfo? CurrentStream => null;
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, null, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("channel", "channel", false, true);
        public void BeginSession() { }
        public void EndSession() { }
    }

    public class InertProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod is not null && targetMethod.ReturnType != typeof(void) && targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
    }

    private sealed class StubYouTubeAccountDirectory(YouTubeAccountSettings settings) : IPlatformAccountDirectory
    {
        public StreamingPlatform Platform => StreamingPlatform.YouTube;
        public bool CanRemove => false;

        public IReadOnlyList<PlatformAccount> ListAccounts() =>
        [
            new(
                new(StreamingPlatform.YouTube, "pending-yt"),
                "BotYT",
                [new AuthContextSummary(AuthContextIds.Default, PlatformAuthRole.Bot, "BotYT", "pending-yt", "BotYT", true, true)]),
        ];

        public IRoleAccountSettings? LoadAuthorization(PlatformAuthRole role, string contextId) =>
            role == PlatformAuthRole.Bot ? settings : null;

        public IReadOnlyList<PlatformAccountOperation> GetPermissions(PlatformAuthRole role) => [];
        public bool VerifyPersistedAuthorization(PlatformAuthRole role, string contextId, string accountId) => true;
        public (IReadOnlyList<(PlatformAuthRole Role, string ContextId)> Removed, bool Written) RemoveAccount(string accountId) => ([], false);
        public (IReadOnlyList<string> RemovedContextIds, bool Written) RemoveAccountRole(string accountId, PlatformAuthRole role) => ([], false);
    }
}

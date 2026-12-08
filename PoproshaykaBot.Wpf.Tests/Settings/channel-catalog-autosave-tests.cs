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
public sealed class ChannelCatalogAutosaveTests
{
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
}

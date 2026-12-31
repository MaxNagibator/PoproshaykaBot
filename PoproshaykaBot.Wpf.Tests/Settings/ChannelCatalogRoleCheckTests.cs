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
public sealed class ChannelCatalogRoleCheckTests
{
    [TestCase(false, true, false, 0)]
    [TestCase(true, true, false, 1)]
    [TestCase(true, false, false, 1)]
    [TestCase(true, false, true, 1)]
    public async Task ChannelCatalog_rechecks_saved_youtube_role_only_when_forced_and_keeps_page_clean(
        bool force, bool allowed, bool networkError, int expectedVerifyCalls)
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
            if (networkError)
            {
                throw new System.Net.Http.HttpRequestException();
            }

            return allowed ? new(true, "UC_BOT") : new(false, null, "Доступ отклонён.");
        };

        harness.Catalog.SelectedPlatform = StreamingPlatform.YouTube;
        harness.Catalog.Load();

        var state = await harness.Catalog.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force);
        var canLeave = await harness.Page.TrySaveUnsavedChangesAsync();
        var role = harness.Catalog.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Bot);

        var shouldStayVerified = allowed || networkError;
        var expectedSeverity = networkError ? StatusSeverity.Warning : allowed ? StatusSeverity.Success : StatusSeverity.Error;
        Assert.Multiple(() =>
        {
            Assert.That(verifyCalls, Is.EqualTo(expectedVerifyCalls));
            Assert.That(state.Severity, Is.EqualTo(expectedSeverity));
            Assert.That(role.NeedsVerification, Is.EqualTo(!shouldStayVerified));
            Assert.That(harness.Page.HasUnsavedChanges, Is.False);
            Assert.That(canLeave, Is.True);
        });

        var onDisk = new ChannelCatalogStore(filePath: harness.CatalogFilePath);
        var saved = onDisk.FindEntry(new(StreamingPlatform.YouTube, "UC_1"))!;
        Assert.That(saved.GetAccountAssignment(PlatformAuthRole.Bot)!.IsVerified, Is.EqualTo(shouldStayVerified));
        harness.Catalog.Load();
        Assert.That(harness.Catalog.VisibleChannels.Single().Roles.Single(r => r.Role == PlatformAuthRole.Bot).NeedsVerification,
            Is.EqualTo(!shouldStayVerified));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Channel_check_caches_only_the_catalog_it_checked(bool addChannel)
    {
        await using var harness = new TestHarness();
        var platform = StreamingPlatform.YouTube;
        harness.YouTubeAccountsStore.SaveAll("secret",
            new() { ChannelId = "UC_BOT", ChannelTitle = "Bot", AccessToken = "tok", RefreshToken = "ref" }, new());
        harness.CatalogStore.Save(new()
        {
            Channels = [new() { Platform = platform, ChannelId = "UC_1", DisplayName = "One", IsConfigured = true, BotAccountId = "UC_BOT" }],
        });
        var catalog = harness.Catalog;
        catalog.SelectedPlatform = platform;
        catalog.Load();
        var gate = new TaskCompletionSource<ChannelAccessVerification>();
        harness.YouTubeAdapter.AsyncVerifyHandler = (_, _, _, _) => gate.Task;
        var coordinator = harness.Page.StepCheck;
        var checking = coordinator.CheckStepAsync(platform, MultistreamPlatformStep.Channels, force: true);
        Assert.That(checking.IsCompleted, Is.False);
        if (addChannel)
        {
            harness.YouTubeAdapter.ResolvedChannel = new(new(platform, "UC_2"), "Two", "two", "https://example.org/two");
            catalog.NewChannelInput = "two";
            await catalog.AddChannelCommand.ExecuteAsync(null);
            Assert.That(catalog.VisibleChannels, Has.Count.EqualTo(2));
        }

        gate.SetResult(new(true, "UC_BOT"));
        var result = await checking;
        var cached = coordinator.GetCached(platform, MultistreamPlatformStep.Channels);
        Assert.That(cached, addChannel ? Is.Null : Is.SameAs(result));
        Assert.That(result.Severity, addChannel ? Is.Not.EqualTo(StatusSeverity.Success) : Is.EqualTo(StatusSeverity.Success));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Superseded_channel_check_cannot_end_a_new_check_for_the_same_role(bool manual)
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
        var cancelled = manual
            ? role.VerifyCommand.ExecuteAsync(null)
            : harness.Catalog.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force: true, ct: cts.Token);
        await cts.CancelAsync();
        harness.YouTubeAdapter.AsyncVerifyHandler = (_, _, _, _) => newer.Task;
        var active = harness.Catalog.CheckPlatformChannelsAsync(StreamingPlatform.YouTube, force: true);

        older.SetResult(new(false, null, "Устаревший ответ"));
        if (manual)
        {
            await cancelled;
        }
        else
        {
            Assert.CatchAsync<OperationCanceledException>(async () => await cancelled);
        }
        Assert.That(role.IsBusy, Is.True);
        Assert.That(role.Status, Is.EqualTo("Проверяем доступ…"));

        newer.SetResult(new(true, "UC_BOT"));
        var result = await active;
        Assert.That(result.Severity, Is.EqualTo(StatusSeverity.Success));
        Assert.That(role.IsBusy, Is.False);
        Assert.That(role.NeedsVerification, Is.False);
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
}

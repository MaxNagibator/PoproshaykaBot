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

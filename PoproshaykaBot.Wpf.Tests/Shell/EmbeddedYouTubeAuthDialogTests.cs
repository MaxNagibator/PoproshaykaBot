using KeepShell.Services.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.Views.Dialogs;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Tests.Shell;

[TestFixture]
public class EmbeddedYouTubeAuthDialogTests
{
    private const string LeakedSecret = "yt-secret-0123456789";

    private static readonly EmbeddedYouTubeAuthRequest Request = new(
        PlatformAuthRole.Bot,
        "yt-client-id",
        "yt-client-secret",
        [YouTubeScopes.ForceSsl]);

    [Test]
    public async Task Successful_flow_binds_browser_profile_and_requests_close()
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request);

        var closeRequests = 0;
        viewModel.CloseRequested += (_, _) => closeRequests++;

        var flow = viewModel.RunFlowAsync();
        Assert.That(oauth.IsStarted, Is.True);

        var expected = new YouTubeOAuthFlowResult("yt-access", "yt-refresh", [YouTubeScopes.ForceSsl], "UC1", "MyYT", 3600);
        oauth.Completion.SetResult(expected);
        await flow;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Result.Outcome, Is.EqualTo(EmbeddedYouTubeAuthOutcome.Completed));
            Assert.That(viewModel.ShouldKeepBrowserProfile, Is.True);
            Assert.That(viewModel.UserDataFolder, Is.EqualTo(WebView2UserDataFolders.ResolveYouTubeAccounts()));
            Assert.That(viewModel.Result.Flow, Is.EqualTo(expected with { BrowserProfileName = viewModel.BrowserProfileName }));
            Assert.That(Guid.TryParseExact(viewModel.BrowserProfileName, "N", out _), Is.True);
            Assert.That(closeRequests, Is.EqualTo(1));
            Assert.That(oauth.HasStatusSubscribers, Is.False);
        }
    }

    [TestCase(null)]
    [TestCase("0123456789abcdef0123456789abcdef")]
    public async Task Cancel_aborts_flow_and_keeps_only_previously_saved_profiles(string? profileName)
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request with { BrowserProfileName = profileName });

        var flow = viewModel.RunFlowAsync();
        Assert.That(oauth.HasStatusSubscribers, Is.True);

        viewModel.Cancel();
        await flow;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Result.Outcome, Is.EqualTo(EmbeddedYouTubeAuthOutcome.Canceled));
            Assert.That(viewModel.Result.Flow, Is.Null);
            Assert.That(viewModel.ShouldKeepBrowserProfile, Is.EqualTo(profileName is not null));
            Assert.That(viewModel.BrowserProfileName == profileName, Is.EqualTo(profileName is not null));
            Assert.That(oauth.HasStatusSubscribers, Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Recovery_waits_for_profile_choice_before_opening_browser(bool reuse)
    {
        const string savedProfile = "0123456789abcdef0123456789abcdef";
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request, [new(savedProfile, "Сохранённый профиль")]);
        var choice = viewModel.WaitForBrowserProfileAsync(CancellationToken.None);
        Assert.That(choice.IsCompleted, Is.False);

        if (reuse)
        {
            viewModel.SelectedBrowserProfile = viewModel.BrowserProfiles[1];
        }

        viewModel.ContinueWithBrowserProfileCommand.Execute(null);
        await choice;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.BrowserProfileName == savedProfile, Is.EqualTo(reuse));
            Assert.That(viewModel.ShouldKeepBrowserProfile, Is.EqualTo(reuse));
            Assert.That(oauth.IsStarted, Is.False);
        }
    }

    [TestCase("UC1", true)]
    [TestCase("UC2", false)]
    public async Task Linked_profile_cannot_authorize_a_different_channel(string returnedAccountId, bool accepted)
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request, [new("0123456789abcdef0123456789abcdef", "Сохранённый аккаунт", "UC1")]);
        viewModel.SelectedBrowserProfile = viewModel.BrowserProfiles[1];
        viewModel.ContinueWithBrowserProfileCommand.Execute(null);

        var flow = viewModel.RunFlowAsync();
        oauth.Completion.SetResult(new("yt-access", "yt-refresh", [YouTubeScopes.ForceSsl], returnedAccountId, "Channel", 3600));
        await flow;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Result.Outcome, Is.EqualTo(accepted ? EmbeddedYouTubeAuthOutcome.Completed : EmbeddedYouTubeAuthOutcome.Failed));
            Assert.That(viewModel.Result.Flow?.ChannelId, Is.EqualTo(accepted ? returnedAccountId : null));
            Assert.That(viewModel.ShouldKeepBrowserProfile, Is.True);
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Recovery_dialog_shows_profile_picker_before_starting_webview()
    {
        TestResources.Ensure();
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request,
        [
            new("0123456789abcdef0123456789abcdef", "Профиль от 24.11.2026 21:51:54"),
        ]);
        var window = new EmbeddedTwitchAuthWindow(viewModel);
        OffScreenWindow.Prepare(window, 620, 760);
        try
        {
            window.Show();
            window.Dispatcher.Invoke(static () => { }, DispatcherPriority.Loaded);
            window.UpdateLayout();
            var picker = (ContentControl)window.FindName("YouTubeProfilePicker");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(picker.IsVisible, Is.True);
                Assert.That(picker.ActualWidth, Is.GreaterThan(0));
                Assert.That(oauth.IsStarted, Is.False);
            }

            TestResources.CaptureAccountLayout((FrameworkElement)window.Content, "youtube-browser-profile-picker", 620, 760);
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void Browser_profile_picker_filters_by_account_and_shows_unlinked_profiles()
    {
        const string linked = "0123456789abcdef0123456789abcdef";
        const string unlinked = "a123456789abcdef0123456789abcdef";
        const string empty = "b123456789abcdef0123456789abcdef";
        var root = Directory.CreateTempSubdirectory("youtube-oauth-profiles-");
        try
        {
            foreach (var name in new[] { $"WV2Profile_{linked}", $"WV2Profile_{unlinked}", "Default", "WV2Profile_unknown" })
            {
                var profile = root.CreateSubdirectory(Path.Combine("EBWebView", name));
                File.WriteAllText(Path.Combine(profile.FullName, "Preferences"), "{}");
            }

            root.CreateSubdirectory(Path.Combine("EBWebView", $"WV2Profile_{empty}"));
            var store = new YouTubeAccountsStore(filePath: Path.Combine(root.FullName, "accounts.json"));
            store.Mutate(PlatformAuthRole.Bot, account =>
            {
                account.ChannelId = "UC1";
                account.BrowserProfileName = linked;
            });

            var accounts = store.ListAccounts();
            var all = EmbeddedYouTubeAuthDialog.FindBrowserProfiles(root.FullName, accounts, null, NullLogger.Instance);
            var forOtherAccount = EmbeddedYouTubeAuthDialog.FindBrowserProfiles(root.FullName, accounts, "UC2", NullLogger.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(all.Select(static choice => choice.Name), Is.EquivalentTo(new[] { linked, unlinked }));
                Assert.That(all.Single(choice => choice.Name == linked).AccountId, Is.EqualTo("UC1"));
                Assert.That(forOtherAccount.Select(static choice => choice.Name), Is.EqualTo(new[] { unlinked }));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Failure_never_leaks_secret_and_keeps_window_open_for_user()
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request);

        var closeRequests = 0;
        viewModel.CloseRequested += (_, _) => closeRequests++;

        var flow = viewModel.RunFlowAsync();
        oauth.Completion.SetException(new YouTubeOAuthException(
            $"client_secret={LeakedSecret}",
            errorCode: "invalid_client",
            statusCode: HttpStatusCode.Unauthorized));
        await flow;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Result.Outcome, Is.EqualTo(EmbeddedYouTubeAuthOutcome.Failed));
            Assert.That(viewModel.ShouldKeepBrowserProfile, Is.False);
            Assert.That(viewModel.Result.Message, Does.Not.Contain(LeakedSecret));
            Assert.That(viewModel.StatusMessage, Does.Not.Contain(LeakedSecret));
            Assert.That(viewModel.ErrorDescription, Does.Not.Contain(LeakedSecret));
            Assert.That(closeRequests, Is.Zero);
            Assert.That(oauth.HasStatusSubscribers, Is.False);
        }
    }

    [Test]
    public void Runtime_missing_switches_to_unavailable_with_download_option()
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request with { IsCombined = true });

        viewModel.ShowRuntimeMissing();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Title, Is.EqualTo("Авторизация в YouTube"));
            Assert.That(viewModel.Result.Outcome, Is.EqualTo(EmbeddedYouTubeAuthOutcome.Unavailable));
            Assert.That(viewModel.HasError, Is.True);
            Assert.That(viewModel.CanDownloadRuntime, Is.True);
            Assert.That(viewModel.CanSwitchToBrowser, Is.True);
            Assert.That(viewModel.StatusMessage, Is.Empty);
            Assert.That(viewModel.Result.Message, Does.Contain("системный браузер"));
        }
    }

    [Test]
    public void SwitchToBrowser_closes_dialog_with_SwitchToBrowser_outcome()
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request);

        var closeRequests = 0;
        viewModel.CloseRequested += (_, _) => closeRequests++;

        viewModel.ShowRuntimeMissing();
        viewModel.SwitchToBrowserCommand.Execute(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.Result.Outcome, Is.EqualTo(EmbeddedYouTubeAuthOutcome.SwitchToBrowser));
            Assert.That(viewModel.Result.Flow, Is.Null);
            Assert.That(closeRequests, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Status_updates_filter_by_role()
    {
        var oauth = new FakeYouTubeOAuthService();
        using var viewModel = Create(oauth);
        viewModel.Configure(Request);

        var flow = viewModel.RunFlowAsync();
        oauth.RaiseStatus(PlatformAuthRole.Broadcaster, "чужая роль");
        oauth.RaiseStatus(PlatformAuthRole.Bot, "Ожидание подтверждения входа в Google...");

        Assert.That(viewModel.StatusMessage, Is.EqualTo("Ожидание подтверждения входа в Google..."));

        viewModel.Cancel();
        await flow;
    }

    private static EmbeddedYouTubeAuthDialogViewModel Create(FakeYouTubeOAuthService oauth) =>
        new(oauth, new FakeShellLauncher(), new InlineUiDispatcher(), NullLogger<EmbeddedYouTubeAuthDialogViewModel>.Instance);

    private sealed class InlineUiDispatcher : IUiDispatcher
    {
        public bool HasAccess => true;
        public void Invoke(Action action) => action();
        public IUiTimer CreateTimer(TimeSpan interval, Action tick) => throw new NotSupportedException();
    }

    private sealed class FakeShellLauncher : IShellLauncher
    {
        public bool Open(string pathOrUrl) => true;
        public bool Reveal(string path) => true;
        public bool Start(string executable, params string[] arguments) => true;
    }

    private sealed class FakeYouTubeOAuthService : IYouTubeOAuthService
    {
        public event Action<PlatformAuthRole, string>? StatusChanged;
        public bool IsStarted { get; private set; }
        public bool HasStatusSubscribers => StatusChanged is not null;
        public TaskCompletionSource<YouTubeOAuthFlowResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RaiseStatus(PlatformAuthRole role, string message) => StatusChanged?.Invoke(role, message);

        public Task<YouTubeOAuthFlowResult> StartOAuthFlowToDraftAsync(
            PlatformAuthRole role,
            string clientId,
            string clientSecret,
            string[]? scopes,
            Action<string> onAuthUrlReady,
            CancellationToken ct = default)
        {
            onAuthUrlReady("https://accounts.google.com/o/oauth2/v2/auth?client_id=yt-client-id&prompt=select_account%20consent");
            IsStarted = true;
            return Completion.Task.WaitAsync(ct);
        }

        public Task<YouTubeOAuthFlowResult> StartOAuthFlowAsync(
            PlatformAuthRole role,
            string clientId,
            string clientSecret,
            string[]? scopes,
            Action<string> onAuthUrlReady,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string> RefreshTokenAsync(PlatformAuthRole role, string clientId, string clientSecret, string refreshToken, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string?> GetAccessTokenAsync(PlatformAuthRole role, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public bool TryClearAccessToken(PlatformAuthRole role, string expectedToken) => throw new NotSupportedException();

        public void ClearAccount(PlatformAuthRole role, bool publishAuthorizationRefreshed = false) => throw new NotSupportedException();
    }
}

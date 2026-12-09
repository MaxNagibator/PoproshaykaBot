using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Display;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Twitch.Helix;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Streaming;

namespace PoproshaykaBot.Core.Tests.Chat.Display;

[TestFixture]
public sealed class EmbeddedChatThemeTests
{
    private DirectoryInfo _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("embedded-chat-theme-tests");
    }

    [TearDown]
    public void TearDown()
    {
        _directory.Delete(recursive: true);
    }

    [TestCase(true, "1")]
    [TestCase(false, "0")]
    public void GetTwitchThemeCookieValue_ReturnsExpectedCookieValue(bool isDarkTheme, string expected)
    {
        Assert.That(EmbeddedChatTheme.GetTwitchThemeCookieValue(isDarkTheme), Is.EqualTo(expected));
    }

    [TestCase(null, false, "f6=80000")]
    [TestCase(null, true, "f6=400")]
    [TestCase("", false, "f6=80000")]
    [TestCase("", true, "f6=400")]
    [TestCase("&&&", true, "f6=400")]
    [TestCase("f6=400", false, "f6=80000")]
    [TestCase("f6=80000", true, "f6=400")]
    [TestCase("f6=40000", false, "f6=80000")]
    [TestCase("f6=40000", true, "f6=400")]
    [TestCase("f6=80400", false, "f6=80000")]
    [TestCase("f6=c0400", true, "f6=400")]
    [TestCase("tz=Europe.Moscow&f6=41234&f4=4000000", false, "tz=Europe.Moscow&f6=81234&f4=4000000")]
    [TestCase("tz=Europe.Moscow&f6=81234&f4=4000000", true, "tz=Europe.Moscow&f6=1634&f4=4000000")]
    [TestCase("tz=UTC&f4=4000000", false, "tz=UTC&f4=4000000&f6=80000")]
    [TestCase("tz=UTC&f4=4000000", true, "tz=UTC&f4=4000000&f6=400")]
    [TestCase("f6=INVALID&hl=ru", false, "f6=80000&hl=ru")]
    [TestCase("f6=&hl=ru", true, "f6=400&hl=ru")]
    [TestCase("f6=0x400&hl=ru", false, "f6=80000&hl=ru")]
    [TestCase("f6=ABCDEF&hl=ru", true, "f6=a3cdef&hl=ru")]
    [TestCase("tz=UTC&&f6=400&&hl=ru&", false, "tz=UTC&f6=80000&hl=ru")]
    [TestCase("tz=UTC&f6=400&hl=ru&f6=80000", false, "tz=UTC&f6=80000&hl=ru")]
    [TestCase("f6=invalid&tz=UTC&f6=41234", true, "f6=400&tz=UTC")]
    [TestCase("f6=123456789abcdef012345&hl=ru", true, "f6=400&hl=ru")]
    public void UpdateYouTubePrefCookieValue_HandlesThemeBitsAndPreservesSegments(
        string? existingValue,
        bool isDarkTheme,
        string expected)
    {
        Assert.That(EmbeddedChatTheme.UpdateYouTubePrefCookieValue(existingValue, isDarkTheme), Is.EqualTo(expected));
    }

    [TestCase(true, "dark", "light")]
    [TestCase(false, "light", "dark")]
    public void BuildThemeStyleScript_TargetsRequestedColorScheme(
        bool isDarkTheme,
        string expectedScheme,
        string unexpectedScheme)
    {
        var script = EmbeddedChatTheme.BuildThemeStyleScript(isDarkTheme);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(script, Does.Contain($"const scheme = '{expectedScheme}';"));
            Assert.That(script, Does.Contain("poproshayka-chat-theme"));
            Assert.That(script, Does.Contain("root.style.colorScheme = scheme;"));
            Assert.That(script, Does.Contain(":root { color-scheme: ${scheme} !important; }"));
            Assert.That(script, Does.Contain("document.head || root"));
            Assert.That(script, Does.Contain("DOMContentLoaded"));
            Assert.That(script, Does.Not.Contain($"const scheme = '{unexpectedScheme}';"));
        }
    }

    [Test]
    public void TwitchChatPlatform_AppliesPreferredColorScheme_IsTrue()
    {
        var platform = CreateTwitchPlatform();

        Assert.That(platform.AppliesPreferredColorScheme, Is.True);
    }

    [TestCase("streamer", null, null, null, true, "https://www.twitch.tv/popout/streamer/chat?darkpopout=&popout=")]
    [TestCase("streamer", null, null, null, false, "https://www.twitch.tv/popout/streamer/chat?popout=")]
    [TestCase(" stream er ", "target", "connected", "debug", true, "https://www.twitch.tv/popout/stream%20er/chat?darkpopout=&popout=")]
    [TestCase(" ", " target_login ", "connected", "debug", false, "https://www.twitch.tv/popout/target_login/chat?popout=")]
    [TestCase(null, " ", " connected_login ", "debug", true, "https://www.twitch.tv/popout/connected_login/chat?darkpopout=&popout=")]
    [TestCase(null, null, null, " target_provider ", false, "https://www.twitch.tv/popout/target_provider/chat?popout=")]
    [TestCase(null, null, null, null, true, null)]
    [TestCase("", " ", " ", " ", false, null)]
    public void TwitchChatPlatform_BuildNativeChatUrl_ResolvesLoginAndThemeQuery(
        string? streamLogin,
        string? targetChannelLogin,
        string? connectedChannel,
        string? providerLogin,
        bool isDarkTheme,
        string? expectedUrl)
    {
        var platform = CreateTwitchPlatform(connectedChannel, providerLogin);
        var stream = streamLogin is null ? null : new StreamInfo { UserLogin = streamLogin };

        var actual = platform.BuildNativeChatUrl(stream, targetChannelLogin, isDarkTheme);

        Assert.That(actual, Is.EqualTo(expectedUrl));
    }

    [Test]
    public void YouTubeChatPlatform_AppliesPreferredColorScheme_IsTrue()
    {
        var platform = CreateYouTubePlatform();

        Assert.That(platform.AppliesPreferredColorScheme, Is.True);
    }

    [TestCase("vid-123", null, true, "https://www.youtube.com/live_chat?v=vid-123&is_popout=1&dark_theme=1")]
    [TestCase("vid-123", null, false, "https://www.youtube.com/live_chat?v=vid-123&is_popout=1&dark_theme=0")]
    [TestCase(" vid&a=b ", "ignored", true, "https://www.youtube.com/live_chat?v=vid%26a%3Db&is_popout=1&dark_theme=1")]
    [TestCase("", "target", true, null)]
    [TestCase(" ", "target", false, null)]
    [TestCase(null, "target", true, null)]
    [TestCase(null, null, false, null)]
    public void YouTubeChatPlatform_BuildNativeChatUrl_ResolvesVideoIdAndThemeQuery(
        string? streamId,
        string? targetChannelLogin,
        bool isDarkTheme,
        string? expectedUrl)
    {
        var platform = CreateYouTubePlatform();
        var stream = streamId is null ? null : new StreamInfo { Id = streamId };

        var actual = platform.BuildNativeChatUrl(stream, targetChannelLogin, isDarkTheme);

        Assert.That(actual, Is.EqualTo(expectedUrl));
    }

    private TwitchChatPlatform CreateTwitchPlatform(string? connectedChannel = null, string? providerLogin = null)
    {
        var targetChannel = Substitute.For<ITargetChannelProvider>();
        targetChannel.Current.Returns(new TargetChannelState(
            providerLogin ?? string.Empty,
            providerLogin ?? string.Empty,
            false,
            true));

        var accounts = new AccountsStore(filePath: Path.Combine(_directory.FullName, "accounts.json"));
        var channels = new PlatformChannelRegistry();
        if (connectedChannel is not null)
        {
            channels.SetChannel(StreamingPlatform.Twitch, connectedChannel);
        }

        var decorations = new ChatDecorationsProvider(Substitute.For<ITwitchHelixClient>());
        var sender = new ChatSender(
            Substitute.For<ITwitchHelixClient>(),
            Substitute.For<IBroadcasterIdProvider>(),
            Substitute.For<IBotUserIdProvider>(),
            targetChannel,
            new(TimeProvider.System),
            NullLogger<ChatSender>.Instance);
        var messenger = new TwitchChatMessenger(sender, accounts, NullLogger<TwitchChatMessenger>.Instance);

        return new TwitchChatPlatform(
            Substitute.For<IStreamStatus>(),
            messenger,
            decorations,
            channels,
            accounts,
            NullLogger<TwitchChatPlatform>.Instance,
            targetChannel);
    }

    private YouTubeChatPlatform CreateYouTubePlatform()
    {
        var targetChannel = Substitute.For<ITargetChannelProvider>();
        targetChannel.Current.Returns(new TargetChannelState(string.Empty, string.Empty, false, false));

        return new YouTubeChatPlatform(
            Substitute.For<IStreamStatus>(),
            new YouTubeSessionContext(),
            Substitute.For<IYouTubeActiveBroadcastSource>(),
            Substitute.For<IPlatformMessenger>(),
            new YouTubeSettingsStore(filePath: Path.Combine(_directory.FullName, "youtube.json")),
            new YouTubeAccountsStore(filePath: Path.Combine(_directory.FullName, "youtube-accounts.json")),
            targetChannel);
    }
}

using KeepShell.Bootstrap;
using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Display;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.IO;
using System.Windows;
using System.Windows.Media;
using DrawingColor = System.Drawing.Color;

namespace PoproshaykaBot.Wpf.Tests.Tiles;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
public sealed class ChatDisplayThemeTests
{
    private DirectoryInfo _directory = null!;
    private ResourceDictionary[]? _previousMergedDictionaries;
    private string? _previousThemeKey;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _previousMergedDictionaries = Application.Current?.Resources.MergedDictionaries.ToArray();
        _previousThemeKey = ThemeManager.Current?.Key;

        var application = TestResources.Ensure();
        if (_previousMergedDictionaries is { Length: > 0 })
        {
            application.Resources.MergedDictionaries.Clear();
            foreach (var source in AppResources.All)
            {
                application.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = source });
            }
        }

        ThemeManager.Register(ThemeManager.DefaultLight);
        ThemeManager.Register(ThemeManager.DefaultDark);
        ThemeManager.Apply(ThemeManager.DefaultLight.Key);
    }

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("chat-display-theme");
        ThemeManager.Apply(ThemeManager.DefaultLight.Key);
    }

    [TearDown]
    public void TearDown()
    {
        ThemeManager.Apply(ThemeManager.DefaultLight.Key);
        _directory.Delete(recursive: true);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (_previousMergedDictionaries is { Length: > 0 })
        {
            application.Resources.MergedDictionaries.Clear();
            foreach (var dictionary in _previousMergedDictionaries)
            {
                application.Resources.MergedDictionaries.Add(dictionary);
            }
        }

        ThemeManager.Apply(_previousThemeKey ?? ThemeManager.DefaultLight.Key);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SetDarkTheme_переключает_Twitch_и_YouTube_одним_открытием_на_панель(bool startDark)
    {
        ThemeManager.Apply(startDark ? ThemeManager.DefaultDark.Key : ThemeManager.DefaultLight.Key);

        var registry = new ChatPlatformRegistry([
            new FakeThemePlatform(
                StreamingPlatform.Twitch,
                "Twitch",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: false,
                appliesPreferredColorScheme: true,
                buildUrl: (_, login, dark) =>
                    $"https://www.twitch.tv/popout/{login}/chat?{(dark ? "darkpopout=&" : string.Empty)}popout="),
            new FakeThemePlatform(
                StreamingPlatform.YouTube,
                "YouTube",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: true,
                appliesPreferredColorScheme: true,
                buildUrl: (stream, _, dark) =>
                    $"https://www.youtube.com/live_chat?v={stream!.Id}&is_popout=1&dark_theme={(dark ? "1" : "0")}"),
        ]);

        using var tile = CreateTile(registry);
        var requests = new List<(ChatDisplayPaneViewModel Pane, bool Reload)>();
        tile.OpenRequested += (pane, reload) => requests.Add((pane, reload));

        var targetDark = !startDark;
        tile.SetDarkTheme(targetDark);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.IsDarkTheme, Is.EqualTo(targetDark));
            Assert.That(requests, Has.Count.EqualTo(2));
            Assert.That(requests, Is.EqualTo(new[]
            {
                (tile.PrimaryChat, false),
                (tile.SecondaryChat, false),
            }));
            Assert.That(tile.PrimaryChat.ChannelUri?.Query, Is.EqualTo(targetDark ? "?darkpopout=&popout=" : "?popout="));
            Assert.That(tile.SecondaryChat.ChannelUri?.Query, Is.EqualTo(targetDark ? "?v=live-1&is_popout=1&dark_theme=1" : "?v=live-1&is_popout=1&dark_theme=0"));
        }
    }

    [Test]
    public void SetDarkTheme_с_той_же_темой_не_вызывает_повторного_открытия()
    {
        var registry = new ChatPlatformRegistry([
            new FakeThemePlatform(
                StreamingPlatform.Twitch,
                "Twitch",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: false,
                appliesPreferredColorScheme: true,
                buildUrl: (_, login, dark) =>
                    $"https://www.twitch.tv/popout/{login}/chat?{(dark ? "darkpopout=&" : string.Empty)}popout="),
        ]);

        using var tile = CreateTile(registry);
        var requests = new List<(ChatDisplayPaneViewModel Pane, bool Reload)>();
        tile.OpenRequested += (pane, reload) => requests.Add((pane, reload));

        tile.SetDarkTheme(false);
        Assert.That(requests, Is.Empty);

        tile.SetDarkTheme(true);
        Assert.That(requests, Has.Count.EqualTo(1));

        tile.SetDarkTheme(true);
        Assert.That(requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void SetDarkTheme_пропускает_оффлайн_YouTube_и_обновляет_только_Twitch()
    {
        var registry = new ChatPlatformRegistry([
            new FakeThemePlatform(
                StreamingPlatform.Twitch,
                "Twitch",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: false,
                appliesPreferredColorScheme: true,
                buildUrl: (_, login, dark) =>
                    $"https://www.twitch.tv/popout/{login}/chat?{(dark ? "darkpopout=&" : string.Empty)}popout="),
            new FakeThemePlatform(
                StreamingPlatform.YouTube,
                "YouTube",
                new FakeStreamStatus(StreamStatus.Offline),
                requiresOnlineStream: true,
                appliesPreferredColorScheme: true,
                buildUrl: (stream, _, dark) =>
                    $"https://www.youtube.com/live_chat?v={stream!.Id}&is_popout=1&dark_theme={(dark ? "1" : "0")}"),
        ]);

        using var tile = CreateTile(registry);
        var requests = new List<(ChatDisplayPaneViewModel Pane, bool Reload)>();
        tile.OpenRequested += (pane, reload) => requests.Add((pane, reload));

        tile.SetDarkTheme(true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.SecondaryChat.IsShown, Is.True);
            Assert.That(tile.SecondaryChat.ChannelUri, Is.Null);
            Assert.That(requests, Is.EqualTo(new[] { (tile.PrimaryChat, false) }));
        }
    }

    [Test]
    public void SetDarkTheme_пропускает_скрытую_панель()
    {
        var registry = new ChatPlatformRegistry([
            new FakeThemePlatform(
                StreamingPlatform.Twitch,
                "Twitch",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: false,
                appliesPreferredColorScheme: true,
                buildUrl: (_, login, dark) =>
                    $"https://www.twitch.tv/popout/{login}/chat?{(dark ? "darkpopout=&" : string.Empty)}popout="),
            new FakeThemePlatform(
                StreamingPlatform.YouTube,
                "YouTube",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: true,
                appliesPreferredColorScheme: true,
                buildUrl: (stream, _, dark) =>
                    $"https://www.youtube.com/live_chat?v={stream!.Id}&is_popout=1&dark_theme={(dark ? "1" : "0")}"),
        ]);

        using var tile = CreateTile(registry);
        tile.SelectModeCommand.Execute(tile.Modes.Single(mode =>
            mode.Platform == StreamingPlatform.Twitch && mode.Layout == ChatDisplayLayout.Single));

        var requests = new List<(ChatDisplayPaneViewModel Pane, bool Reload)>();
        tile.OpenRequested += (pane, reload) => requests.Add((pane, reload));

        tile.SetDarkTheme(true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.SecondaryChat.IsShown, Is.False);
            Assert.That(requests, Is.EqualTo(new[] { (tile.PrimaryChat, false) }));
        }
    }

    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void SetDarkTheme_для_платформы_без_смены_URL_перезагружает_только_при_AppliesPreferredColorScheme(
        bool appliesPreferredColorScheme,
        int expectedCalls)
    {
        var registry = new ChatPlatformRegistry([
            new FakeThemePlatform(
                StreamingPlatform.Twitch,
                "Twitch",
                new FakeStreamStatus(StreamStatus.Online),
                requiresOnlineStream: false,
                appliesPreferredColorScheme: appliesPreferredColorScheme,
                buildUrl: (_, login, _) => $"https://www.twitch.tv/popout/{login}/chat?popout="),
        ]);

        using var tile = CreateTile(registry);
        var requests = new List<(ChatDisplayPaneViewModel Pane, bool Reload)>();
        tile.OpenRequested += (pane, reload) => requests.Add((pane, reload));

        tile.SetDarkTheme(true);

        Assert.That(requests, Has.Count.EqualTo(expectedCalls));
        if (expectedCalls == 1)
        {
            Assert.That(requests[0], Is.EqualTo((tile.PrimaryChat, true)));
        }
    }

    [Test]
    public void WebViewThemeBackground_отклоняет_null_и_обновляет_цвет_при_смене_темы_до_Detach()
    {
        Assert.Throws<ArgumentNullException>(() => WebViewThemeBackground.Attach(null!));

        using var webView = new WebView2();
        var background = WebViewThemeBackground.Attach(webView);
        var lightSurface = SurfaceDrawingColor();

        Assert.That(webView.DefaultBackgroundColor, Is.EqualTo(lightSurface));

        ThemeManager.Apply(ThemeManager.DefaultDark.Key);
        var darkSurface = SurfaceDrawingColor();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(darkSurface, Is.Not.EqualTo(lightSurface));
            Assert.That(webView.DefaultBackgroundColor, Is.EqualTo(darkSurface));
        }

        background.Detach();
        background.Detach();

        ThemeManager.Apply(ThemeManager.DefaultLight.Key);
        Assert.That(webView.DefaultBackgroundColor, Is.EqualTo(darkSurface));
    }

    [Test]
    public void WebViewThemeBackground_ResolvePreferredColorScheme_сопоставляет_темы()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                WebViewThemeBackground.ResolvePreferredColorScheme(ThemeManager.DefaultLight),
                Is.EqualTo(CoreWebView2PreferredColorScheme.Light));
            Assert.That(
                WebViewThemeBackground.ResolvePreferredColorScheme(ThemeManager.DefaultDark),
                Is.EqualTo(CoreWebView2PreferredColorScheme.Dark));
            Assert.That(
                WebViewThemeBackground.ResolvePreferredColorScheme(null),
                Is.EqualTo(CoreWebView2PreferredColorScheme.Auto));
        }
    }

    private static DrawingColor SurfaceDrawingColor()
    {
        var brush = (SolidColorBrush)Application.Current!.TryFindResource(ThemeKeys.BgSurface);
        var color = brush.Color;
        return DrawingColor.FromArgb(color.A, color.R, color.G, color.B);
    }

    private ChatDisplayTileViewModel CreateTile(IChatPlatformRegistry registry)
    {
        var settings = new SettingsManager(
            NullLogger<SettingsManager>.Instance,
            Path.Combine(_directory.FullName, "settings.json"));

        return new(
            settings,
            new FakeTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new FakeShellLauncher(),
            new FakeDialogService(),
            new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance),
            new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _directory.FullName),
            registry);
    }

    private sealed class FakeThemePlatform(
        StreamingPlatform id,
        string displayName,
        IStreamStatus streamStatus,
        bool requiresOnlineStream,
        bool appliesPreferredColorScheme,
        Func<StreamInfo?, string?, bool, string?> buildUrl) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => false;
        public IStreamStatus StreamStatus => streamStatus;
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public bool RequiresOnlineStreamForNativeChat => requiresOnlineStream;
        public bool AppliesPreferredColorScheme => appliesPreferredColorScheme;

        public string? BuildNativeChatUrl(StreamInfo? stream, string? targetChannelLogin, bool isDarkTheme) =>
            buildUrl(stream, targetChannelLogin, isDarkTheme);
    }

    private sealed class FakeStreamStatus(StreamStatus status) : IStreamStatus
    {
        public StreamStatus CurrentStatus { get; } = status;
        public StreamInfo CurrentStream { get; } = new() { Id = "live-1" };
        public StreamStatusSnapshot GetSnapshot() => throw new NotSupportedException();
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class FakeTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("poproshayka", "poproshayka", false, true);

        public void BeginSession()
        {
        }

        public void EndSession()
        {
        }
    }

    private sealed class FakeShellLauncher : IShellLauncher
    {
        public bool Open(string pathOrUrl) => true;
        public bool Reveal(string path) => true;
        public bool Start(string executable, params string[] arguments) => true;
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => false;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => false;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }
}

using PoproshaykaBot.Core.Server;

namespace PoproshaykaBot.Core.Tests.Server;

[TestFixture]
public sealed class ResourceLoaderTests
{
    [TestCase("PoproshaykaBot.Core.Assets.ObsOverlay.html")]
    [TestCase("PoproshaykaBot.Core.Assets.obs.css")]
    [TestCase("PoproshaykaBot.Core.Assets.obs-flow.css")]
    [TestCase("PoproshaykaBot.Core.Assets.obs.js")]
    [TestCase("PoproshaykaBot.Core.Assets.icon.ico")]
    public void ObsOverlayAssetsAreEmbedded(string resourceName)
    {
        var bytes = ResourceLoader.LoadResourceBytes(resourceName);

        Assert.That(bytes, Is.Not.Null);
        Assert.That(bytes, Is.Not.Empty,
            $"Ресурс {resourceName} объявлен, но пуст. Проверьте <EmbeddedResource> в .csproj.");
    }

    [Test]
    public void LoadResourceText_MissingResource_Throws()
    {
        Assert.That(() => ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.does-not-exist.html"),
            Throws.InvalidOperationException.With.Message.Contains("Ресурс не найден"));
    }

    [Test]
    public void LoadResourceText_OverlayHtml_StartsWithDoctype()
    {
        var html = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.ObsOverlay.html");

        Assert.That(html.TrimStart(), Does.StartWith("<!DOCTYPE")
            .IgnoreCase
            .Or.StartWith("<html")
            .IgnoreCase);
    }

    [Test]
    public void ObsAssets_RespectExplicitTimeFormat_ExitHeight_AndScrollPauseReset()
    {
        var js = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.obs.js");
        var css = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.obs.css");
        var demoJs = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.animations-demo.js");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(js, Does.Not.Contain("toLocaleTimeString()"));
            Assert.That(demoJs, Does.Not.Contain("toLocaleTimeString()"));
            Assert.That(js, Does.Contain("clearScrollPauseTimer"));
            Assert.That(js, Does.Contain("--exit-max-height"));
            Assert.That(js, Does.Contain("avatarMissTtlMs"));
            Assert.That(css, Does.Not.Contain("max-height: 100px"));
            Assert.That(css, Does.Contain("var(--exit-max-height"));
            Assert.That(js, Does.Not.Contain("behavior: 'smooth'"));
            Assert.That(js, Does.Contain("stopScrollAnimation"));
        }
    }

    [Test]
    public void ObsFlowAssets_AreEmbeddedAndScopedUnderFlowTheme()
    {
        var html = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.ObsOverlay.html");
        var flowCss = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.obs-flow.css");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(html, Does.Contain("/assets/obs-flow.css"));
            Assert.That(flowCss, Does.Contain("data-overlay-theme=\"flow\""));
            Assert.That(flowCss, Does.Contain("flow-shape"));
            Assert.That(flowCss, Does.Contain("flow-medal"));
            Assert.That(flowCss, Does.Not.Contain("max(16px"));
        }
    }

    [Test]
    public void ObsCss_OrdersSubscriberBeforeHigherRoles()
    {
        var css = ResourceLoader.LoadResourceText("PoproshaykaBot.Core.Assets.obs.css");

        var subscriber = css.IndexOf(".message.subscriber {", StringComparison.Ordinal);
        var vip = css.IndexOf(".message.vip {", StringComparison.Ordinal);
        var moderator = css.IndexOf(".message.moderator {", StringComparison.Ordinal);
        var broadcaster = css.IndexOf(".message.broadcaster {", StringComparison.Ordinal);

        var subscriberAvatar = css.IndexOf(".message.subscriber .avatar {", StringComparison.Ordinal);
        var vipAvatar = css.IndexOf(".message.vip .avatar {", StringComparison.Ordinal);
        var moderatorAvatar = css.IndexOf(".message.moderator .avatar {", StringComparison.Ordinal);
        var broadcasterAvatar = css.IndexOf(".message.broadcaster .avatar {", StringComparison.Ordinal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subscriber, Is.GreaterThanOrEqualTo(0));
            Assert.That(vip, Is.GreaterThan(subscriber));
            Assert.That(moderator, Is.GreaterThan(vip));
            Assert.That(broadcaster, Is.GreaterThan(moderator));

            Assert.That(subscriberAvatar, Is.GreaterThanOrEqualTo(0));
            Assert.That(vipAvatar, Is.GreaterThan(subscriberAvatar));
            Assert.That(moderatorAvatar, Is.GreaterThan(vipAvatar));
            Assert.That(broadcasterAvatar, Is.GreaterThan(moderatorAvatar));
        }
    }
}

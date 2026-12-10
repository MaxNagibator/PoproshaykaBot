using Microsoft.Extensions.DependencyInjection;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Server.Endpoints;
using System.Net;
using System.Text.Json;

namespace PoproshaykaBot.Core.Tests.Server.Endpoints;

[TestFixture]
public sealed class OverlayImageEndpointTests
{
    [Test]
    public async Task ServesOnlyImportedCopiesByIdAndRepairsDamagedCopiesOnReimport()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new OverlayImageStore(directory.FullName);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
            var id = store.Save(png);
            var path = store.Find(id)!;
            await File.WriteAllTextAsync(path, "broken");
            Assert.That(store.Save(png), Is.EqualTo(id));
            Assert.That(directory.GetFiles(), Has.Length.EqualTo(1));
            using var server = await EndpointTestServer.CreateAsync(s => s.AddRouting(), _ => new OverlayImageEndpoint(store));
            using var client = server.CreateClient();
            using var ok = await client.GetAsync("/api/overlay-images/" + id);
            Assert.That(ok.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
            Assert.That(await ok.Content.ReadAsByteArrayAsync(), Is.EqualTo(png));
            foreach (var invalid in new[] { "private.json", "..%2fsettings%2faccounts.json", new string('b', 64) })
            {
                using var missing = await client.GetAsync("/api/overlay-images/" + invalid);
                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestCase(true, CommandSettings.ChatAndOverlay, true)]
    [TestCase(true, CommandResponseTarget.Overlay, true)]
    [TestCase(false, CommandSettings.ChatAndOverlay, false)]
    [TestCase(true, CommandResponseTarget.Chat, false)]
    [TestCase(true, CommandResponseTarget.None, false)]
    [TestCase(true, CommandSettings.WhisperToCaller | CommandResponseTarget.Overlay, false)]
    public void OverlayDtoNeverExposesAttachmentsOutsideTheBotOverlayRoute(bool bot, CommandResponseTarget target, bool visible)
    {
        var mark = new CommandResponseMark("reply", target).WithImage(new string('f', 64));
        var dto = JsonSerializer.SerializeToElement(DtoMapper.ToServerMessage(new()
        {
            Platform = StreamingPlatform.Twitch, Message = "Сообщение", IsBot = bot, CommandResponse = mark,
        }, new() { ShowMessageImages = false }));
        Assert.That(dto.GetProperty("overlayImage").ValueKind, Is.EqualTo(visible ? JsonValueKind.Object : JsonValueKind.Null));
        Assert.That(dto.GetProperty("message").GetString(), Is.EqualTo("Сообщение"));
        Assert.That(dto.GetProperty("images").GetArrayLength(), Is.Zero);
    }
}

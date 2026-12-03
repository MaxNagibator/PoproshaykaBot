using PoproshaykaBot.Core.Twitch.Chat;
using System.Text.Json;

namespace PoproshaykaBot.Core.Tests.Twitch.Chat;

[TestFixture]
public sealed class EventSubChatMessageMapperTests
{
    private const string BotId = "bot-42";
    private const string ViewerId = "viewer-7";

    [TestCase("sub", "Подписка")]
    [TestCase("sub_gift", "Подписка в подарок")]
    [TestCase("announcement", "Объявление")]
    public void Notice_MapsScopedActivityWithoutRequiringUserText(string kind, string label)
    {
        using var document = JsonDocument.Parse($$$"""
            {"event":{"notice_type":"{{{kind}}}","message_id":"notice-1","broadcaster_user_id":"123",
              "broadcaster_user_login":"channel","system_message":"Уведомление", "message":null}}
            """);
        var root = document.RootElement;
        var notice = EventSubChatMessageMapper.MapNotice(root, root.GetProperty("event"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notice!.ActivityLabel, Is.EqualTo(label));
            Assert.That(notice.ChannelId, Is.EqualTo("123"));
            Assert.That(notice.Message, Is.EqualTo("Уведомление"));
            Assert.That(notice.IsStandaloneActivity, Is.True);
        }
    }

    [TestCase("{\"title\":\"Выбрать игру\",\"cost\":50}", "Выбрать игру — Привет")]
    [TestCase("{\"type\":\"random_sub_emote_unlock\",\"channel_points\":50,\"emote\":{\"name\":\"Kappa\"}}",
        "Открыт эмот Kappa — Привет")]
    [TestCase("{\"type\":\"send_highlighted_message\",\"channel_points\":50}", null)]
    public void Redemption_UsesRewardDetailsAndLeavesHighlightsInChat(string reward, string? text)
    {
        using var document = JsonDocument.Parse($$"""
            {"broadcaster_user_id":"123","id":"redemption","reward":{{reward}},"user_input":"Привет"}
            """);
        var message = EventSubChatMessageMapper.MapRedemption(document.RootElement);
        Assert.That(message?.Message, Is.EqualTo(text));
        if (text is not null)
        {
            Assert.That(message!.ActivityLabel, Is.EqualTo("Баллы канала · 50"));
        }
    }

    private static JsonElement Payload(string chatterUserId, string? color = null)
    {
        var colorField = color is null ? string.Empty : $", \"color\": \"{color}\"";

        var json = $$"""
                     {
                       "event": {
                         "broadcaster_user_login": "channel",
                         "message_id": "msg-1",
                         "chatter_user_id": "{{chatterUserId}}",
                         "chatter_user_login": "chatter",
                         "chatter_user_name": "Chatter"{{colorField}},
                         "message": { "text": "привет" },
                         "badges": []
                       }
                     }
                     """;

        return JsonDocument.Parse(json).RootElement;
    }

    [Test]
    public void Map_WhenChatterIsBot_MarksIsBotTrue()
    {
        var message = EventSubChatMessageMapper.Map(Payload(BotId), BotId);

        Assert.That(message.IsBot, Is.True);
    }

    [Test]
    public void Map_WhenChatterIsViewer_LeavesIsBotFalse()
    {
        var message = EventSubChatMessageMapper.Map(Payload(ViewerId), BotId);

        Assert.That(message.IsBot, Is.False);
    }

    [Test]
    public void Map_WhenBotIdIsNull_LeavesIsBotFalse()
    {
        var message = EventSubChatMessageMapper.Map(Payload(BotId));

        Assert.That(message.IsBot, Is.False);
    }

    [Test]
    public void Map_WhenBotIdIsEmpty_LeavesIsBotFalse()
    {
        var message = EventSubChatMessageMapper.Map(Payload(BotId), string.Empty);

        Assert.That(message.IsBot, Is.False);
    }

    [Test]
    public void Map_WhenColorIsValidHex_PreservesIt()
    {
        var message = EventSubChatMessageMapper.Map(Payload(ViewerId, "#FF0000"), BotId);

        Assert.That(message.Color, Is.EqualTo("#FF0000"));
    }

    [Test]
    public void Map_WhenColorIsMissing_ReturnsEmpty()
    {
        var message = EventSubChatMessageMapper.Map(Payload(ViewerId), BotId);

        Assert.That(message.Color, Is.Empty);
    }

    [Test]
    public void Map_WhenColorIsEmptyString_ReturnsEmpty()
    {
        var message = EventSubChatMessageMapper.Map(Payload(ViewerId, ""), BotId);

        Assert.That(message.Color, Is.Empty);
    }

    [Test]
    public void Map_WhenColorIsMalformed_ReturnsEmpty()
    {
        var message = EventSubChatMessageMapper.Map(Payload(ViewerId, "red"), BotId);

        Assert.That(message.Color, Is.Empty);
    }
}

using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;

namespace PoproshaykaBot.Core.Tests.YouTube.Chat;

[TestFixture]
public class YouTubeChatMessageMapperTests
{
    [Test]
    public void StandardEmojiPreservesYouTubeArtworkAndUtf16Offsets()
    {
        const string emoji = "🤣";
        const string image = "https://fonts.gstatic.com/s/e/notoemoji/latest/1f923/emoji.svg";
        var item = new YouTubeLiveChatItem("message", YouTubeLiveChatItemKind.TextMessage, null,
            $"  А {emoji} 🤣", string.Empty, new("UCviewer", "Зритель", false, false, false, false), "textMessageEvent",
            Runs: [new(YouTubeChatRunKind.Text, "  А "), new(YouTubeChatRunKind.Emoji, emoji, emoji, ImageUrl: image),
                new(YouTubeChatRunKind.Text, " 🤣")]);

        var message = new YouTubeChatMessageMapper().Map(item, "Канал", "bot", "owner").Message!;
        var emote = message.Emotes.Single();
        Assert.That(emote.Name, Is.EqualTo(emoji));
        Assert.That(emote.ImageUrl, Is.EqualTo(image));
        Assert.That(emote.StartIndex, Is.EqualTo(2));
        Assert.That(emote.EndIndex, Is.EqualTo(3));
    }

    [Test]
    public void OfficialPoll_MapsActiveItemAndKeepsOneResultAfterRepeatedDelivery()
    {
        var active = YouTubeRestLiveChatPollingClient.MapResponse("""
            { "activePollItem": { "id":"poll", "snippet": { "type":"pollEvent",
              "pollDetails": { "metadata": { "questionText":"Куда дальше?", "status":"active",
                "options":[{"optionText":"Налево"},{"optionText":"Направо"}] } } } } }
            """);
        var closed = YouTubeRestLiveChatPollingClient.MapResponse("""
            { "items":[ { "id":"poll", "snippet": { "type":"pollEvent",
              "pollDetails": { "metadata": { "questionText":"Куда дальше?", "status":"closed",
                "options":[{"optionText":"Налево","tally":"12"},{"optionText":"Направо","tally":"7"}] } } } } ] }
            """);
        var cursor = new YouTubeChatSessionCursor("chat", DateTimeOffset.UtcNow);
        var mapper = new YouTubeChatMessageMapper();
        var before = mapper.Map(cursor.ProcessBatch(active).HistoricalItems.Single(), "Канал", "bot", "owner", "chat").Message!;
        var after = mapper.Map(cursor.ProcessBatch(closed).HistoricalItems.Single(), "Канал", "bot", "owner", "chat").Message!;
        var repeated = cursor.ProcessBatch(closed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.ActivePollId, Is.EqualTo("poll"));
            Assert.That(before.Message, Does.Contain("Налево / Направо"));
            Assert.That(after.ActivePollId, Is.Null);
            Assert.That(after.ActivityLabel, Is.EqualTo("Опрос завершён"));
            Assert.That(after.Message, Does.Contain("Налево (12) / Направо (7)"));
            Assert.That(repeated.HistoricalItems, Is.Empty);
            Assert.That(repeated.LiveItems, Is.Empty);
        }
    }

    [Test]
    public void Maps_TextMessage_Normalizes_Whitespace_Roles_Badges_And_Preserves_Emoji()
    {
        var mapper = new YouTubeChatMessageMapper();
        var item = new YouTubeLiveChatItem(
            "msg-1",
            YouTubeLiveChatItemKind.TextMessage,
            DateTimeOffset.UtcNow,
            "  Привет\r\nчат\u0001 \U0001F525 :custom_emote:  ",
            string.Empty,
            new("UCviewer1", "@StreamerFan", IsChatOwner: false, IsChatModerator: true, IsChatSponsor: true, IsVerified: true),
            "textMessageEvent");

        var result = mapper.Map(item, "UCchannel", "UCbot", "UCbroadcaster");

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(YouTubeChatMapKind.ChatMessage));
            Assert.That(result.Message, Is.Not.Null);
            Assert.That(result.Message!.Platform, Is.EqualTo(StreamingPlatform.YouTube));
            Assert.That(result.Message.Message, Is.EqualTo("Привет чат \U0001F525 :custom_emote:"));
            Assert.That(result.Message.Username, Is.EqualTo("StreamerFan"));
            Assert.That(result.Message.DisplayName, Is.EqualTo("@StreamerFan"));
            Assert.That(result.Message.IsBroadcaster, Is.False);
            Assert.That(result.Message.IsModerator, Is.True);
            Assert.That(result.Message.IsSubscriber, Is.True);
            Assert.That(result.Message.IsVip, Is.False);
            Assert.That(result.Message.IsBot, Is.False);
            Assert.That(result.Message.Badges, Is.EqualTo(new[] { ("moderator", "1"), ("subscriber", "1"), ("verified", "1") }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SharedAccount_PreservesEmojiTextAndUsesArtworkWhenTransportSuppliesIt(bool hasArtwork)
    {
        const string image = "https://yt3.ggpht.com/image";
        const string text = "  🎮 :sample: :sample:  ";
        var item = new YouTubeLiveChatItem("message", YouTubeLiveChatItemKind.TextMessage, DateTimeOffset.UtcNow,
            text, string.Empty, new("UCshared", "Автор", true, false, true, false,
                AvatarUrl: hasArtwork ? image : null, MembershipBadgeImageUrl: hasArtwork ? image : null), "textMessageEvent",
            Runs: hasArtwork
                ? [new(YouTubeChatRunKind.Text, "  🎮 :sample: "), new(YouTubeChatRunKind.Emoji, ":sample:", "custom", ImageUrl: image, IsCustomEmoji: true),
                    new(YouTubeChatRunKind.Text, "  ")]
                : null);

        var message = new YouTubeChatMessageMapper().Map(item, "Канал", "UCshared", "UCshared").Message!;
        Assert.That(message.Message, Is.EqualTo("🎮 :sample: :sample:"));
        Assert.That(message.IsBot, Is.False);
        Assert.That(message.IsSubscriber, Is.True);
        Assert.That(message.AvatarUrl, Is.EqualTo(hasArtwork ? image : null));
        Assert.That(message.Emotes, Has.Count.EqualTo(hasArtwork ? 1 : 0));
        if (hasArtwork)
        {
            var emote = message.Emotes[0];
            Assert.That(emote.StartIndex, Is.EqualTo(message.Message.LastIndexOf(":sample:", StringComparison.Ordinal)));
            Assert.That(emote.ImageUrl, Is.EqualTo(image));
        }
    }

    [TestCase(nameof(YouTubeLiveChatItemKind.SuperChat), "Super Chat · €2", "super message")]
    [TestCase(nameof(YouTubeLiveChatItemKind.SuperSticker), "Super Sticker · €2", "Улыбка")]
    [TestCase(nameof(YouTubeLiveChatItemKind.NewSponsor), "Новый участник", "Зритель")]
    [TestCase(nameof(YouTubeLiveChatItemKind.MembershipGifting), "Подарочные подписки · 3", "Зритель")]
    [TestCase(nameof(YouTubeLiveChatItemKind.Gift), "Подарок · €2", "super message")]
    public void Maps_Monetization_And_Membership_As_Activity(
        string kindName,
        string expectedLabel,
        string expectedText)
    {
        var kind = Enum.Parse<YouTubeLiveChatItemKind>(kindName);
        var mapper = new YouTubeChatMessageMapper();
        var item = new YouTubeLiveChatItem(
            "evt-1",
            kind,
            DateTimeOffset.UtcNow,
            "super message",
            "super display",
            new("UCdonor", "Donor", false, false, false, false),
            kindName,
            Monetary: kind is YouTubeLiveChatItemKind.SuperChat or YouTubeLiveChatItemKind.SuperSticker or YouTubeLiveChatItemKind.Gift
                ? new(2_000_000, 2, "EUR", "€2", StickerAltText: "Улыбка")
                : null,
            Membership: kind is YouTubeLiveChatItemKind.NewSponsor or YouTubeLiveChatItemKind.MembershipGifting
                ? new(YouTubeMembershipEventKind.NewMember, LevelName: "Зритель",
                    GiftCount: kind == YouTubeLiveChatItemKind.MembershipGifting ? 3 : null)
                : null);

        var result = mapper.Map(item, "UCchannel", "UCbot", "UCbroadcaster");

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(YouTubeChatMapKind.ChatMessage));
            Assert.That(result.Message!.ActivityLabel, Is.EqualTo(expectedLabel));
            Assert.That(result.Message.IsStandaloneActivity, Is.True);
            Assert.That(result.Message.Message, Is.EqualTo(expectedText));
        });
    }

    [Test]
    public void Dedicated_Bot_Is_Tagged_IsBot_While_Shared_Broadcaster_Is_Not_Unless_Tracked()
    {
        var tracker = new StubTracker();
        var mapper = new YouTubeChatMessageMapper(tracker);
        var botItem = new YouTubeLiveChatItem(
            "bot-msg-1",
            YouTubeLiveChatItemKind.TextMessage,
            DateTimeOffset.UtcNow,
            "!hello",
            "!hello",
            new("UCbot", "MyBot", IsChatOwner: false, IsChatModerator: true, IsChatSponsor: false, IsVerified: false),
            "textMessageEvent");

        var dedicated = mapper.Map(botItem, "UCbroadcaster", "UCbot", "UCbroadcaster");
        var sharedUntracked = mapper.Map(
            botItem with { Author = new("UCbroadcaster", "Owner", true, false, false, false) },
            "UCbroadcaster",
            "UCbroadcaster",
            "UCbroadcaster");

        tracker.TrackSent("bot-msg-1");
        var sharedTracked = mapper.Map(
            botItem with { Author = new("UCbroadcaster", "Owner", true, false, false, false) },
            "UCbroadcaster",
            "UCbroadcaster",
            "UCbroadcaster");

        Assert.Multiple(() =>
        {
            Assert.That(dedicated.Message!.IsBot, Is.True);
            Assert.That(sharedUntracked.Message!.IsBot, Is.False);
            Assert.That(sharedTracked.Message!.IsBot, Is.True);
        });
    }

    private sealed class StubTracker : IYouTubeSentMessageTracker
    {
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

        public bool Contains(string messageId, string? liveChatId = null) => _ids.Contains(messageId);

        public void TrackSent(string messageId, string? liveChatId = null) => _ids.Add(messageId);

        public YouTubeInFlightSendScope BeginInFlightSend(string liveChatId, string? expectedNormalizedText) => new();

        public long CaptureInFlightWatermark(string liveChatId) => 0;

        public Task WaitUntilCompletedOrMatchedAsync(
            string liveChatId,
            long watermarkSeq,
            string candidateMessageId,
            TimeSpan timeout,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Tests.Chat.AutomaticMessages;

[TestFixture]
public sealed class AutomaticMessageSelectorTests
{
    [TestCase(true, true, true, "Игровое приветствие")]
    [TestCase(false, true, true, "Общее приветствие")]
    [TestCase(true, false, true, "Общее приветствие")]
    [TestCase(true, true, false, "Общее приветствие")]
    public void Select_ChoosesOneAlternativeAndKeepsIndependentRule(
        bool matchingProfile, bool matchingChannel, bool enabled, string greeting)
    {
        var gaming = Guid.NewGuid();
        var chatting = Guid.NewGuid();
        var block = Guid.NewGuid();
        var twitch = new ChannelKey(StreamingPlatform.Twitch, "twitch");
        var youtube = new ChannelKey(StreamingPlatform.YouTube, "youtube");
        var trigger = AutomaticMessageTrigger.FirstViewerMessage;
        var conditional = new AutomaticMessageRule
        {
            Name = "Игровое приветствие",
            Trigger = trigger,
            AlternativeBlockId = block,
            Enabled = enabled,
            Conditions = new()
            {
                Profiles = [gaming, chatting],
                SourcePlatforms = [StreamingPlatform.Twitch],
                SourceChannels = [twitch, youtube],
            },
        };
        var fallback = new AutomaticMessageRule
        {
            Name = "Общее приветствие",
            Trigger = trigger,
            AlternativeBlockId = block,
            Otherwise = true,
        };
        var independent = new AutomaticMessageRule { Name = "Объявление", Trigger = trigger };
        var fact = new AutomaticMessageFact(trigger, DateTimeOffset.UnixEpoch,
            matchingProfile ? chatting : Guid.NewGuid(), matchingChannel ? twitch : youtube);

        var selected = AutomaticMessageSelector.Select([conditional, fallback, independent], fact);

        Assert.That(selected.Select(rule => rule.Name), Is.EqualTo(new[] { greeting, independent.Name }));
    }

    [TestCase(true, "Образование", true)]
    [TestCase(false, "Образование", false)]
    [TestCase(null, "Образование", false)]
    [TestCase(true, "Игра", false)]
    public void Select_RequiresObservedPrimaryOutputAndMatchingNamedOutput(
        bool? primaryActive, string outputName, bool expected)
    {
        var rule = new AutomaticMessageRule
        {
            Trigger = AutomaticMessageTrigger.ObsOutputStopped,
            ObsOutputName = "образование",
            Conditions = new() { RequirePrimaryTwitchOutput = true },
        };
        var fact = new AutomaticMessageFact(rule.Trigger, DateTimeOffset.UnixEpoch,
            ObsOutputName: outputName, PrimaryTwitchOutputActive: primaryActive);

        Assert.That(AutomaticMessageSelector.Select([rule], fact).Any(), Is.EqualTo(expected));
    }

    [Test]
    public void Select_TimerUsesItsOwnIdentityAndDoesNotNeedSourceChat()
    {
        var first = new AutomaticMessageRule { Trigger = AutomaticMessageTrigger.Timer };
        var second = new AutomaticMessageRule { Trigger = AutomaticMessageTrigger.Timer };
        var fact = new AutomaticMessageFact(first.Trigger, DateTimeOffset.UnixEpoch, TimerRuleId: second.Id);

        Assert.That(AutomaticMessageSelector.Select([first, second], fact).Single(), Is.SameAs(second));
    }
}

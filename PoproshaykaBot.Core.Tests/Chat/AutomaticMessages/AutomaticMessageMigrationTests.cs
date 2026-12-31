using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.AutomaticMessages;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;

namespace PoproshaykaBot.Core.Tests.Chat.AutomaticMessages;

[TestFixture]
public sealed class AutomaticMessageMigrationTests
{
    private DirectoryInfo _directory = null!;
    private SettingsManager _settings = null!;
    private PollsStore _polls = null!;
    private string _rulesPath = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("automatic-message-rules");
        _settings = new(NullLogger<SettingsManager>.Instance, Path.Combine(_directory.FullName, "settings.json"));
        _polls = new(filePath: Path.Combine(_directory.FullName, "polls.json"));
        _rulesPath = Path.Combine(_directory.FullName, "automatic-messages.json");
    }

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    [TestCase(true, 2)]
    [TestCase(false, 0)]
    public void MigrationPreservesLegacyProjection(bool enabled, int timerCount)
    {
        var image = new string('a', 64);
        _settings.Mutate(data =>
        {
            var chat = data.ChatMessages;
            chat.WelcomeEnabled = enabled;
            chat.Welcome = "Привет, {username}";
            chat.FarewellEnabled = enabled;
            chat.Farewell = "До встречи, {username}";
            chat.Connection = string.Empty;
            chat.SetImage(BotMessageKeys.Farewell, image);

            var broadcast = data.Twitch.AutoBroadcast;
            broadcast.StreamStatusNotificationsEnabled = enabled;
            broadcast.AutoBroadcastEnabled = enabled;
            broadcast.StreamStartMessage = "Начинаем";
            broadcast.StreamEndStatsMessage = "Итог: {duration}";
            broadcast.Broadcasts = Enumerable.Range(1, timerCount).Select(index => new ScheduledBroadcastMessage
            {
                Name = $"Рассылка {index}",
                Enabled = index == 1,
                IntervalMinutes = index * 2,
                MessageTemplate = $"Рассылка {index}: {{counter}}",
                BroadcastProfileIds = [Guid.NewGuid()],
                OverlayImageId = index == 1 ? image : null,
                ShowInOverlay = index == 1,
            }).ToList();
        });
        _polls.Mutate(data =>
        {
            var templates = data.ChatTemplates;
            templates.ProgressEnabled = enabled;
            templates.ProgressTemplate = "Лидер {leader}";
            templates.ProgressAnnounceIntervalSeconds = 120;
        });

        var imported = Open().Load();
        var old = _settings.Current.ChatMessages;
        var stream = _settings.Current.Twitch.AutoBroadcast;
        var polls = _polls.Load().ChatTemplates;
        (AutomaticMessageTrigger Trigger, bool Enabled, string Text)[] expected =
        [
            (AutomaticMessageTrigger.FirstViewerMessage, old.WelcomeEnabled, old.Welcome),
            (AutomaticMessageTrigger.ViewerFarewell, old.FarewellEnabled, old.Farewell),
            (AutomaticMessageTrigger.BotConnected, old.ConnectionEnabled, old.Connection),
            (AutomaticMessageTrigger.BotDisconnecting, old.DisconnectionEnabled, old.Disconnection),
            (AutomaticMessageTrigger.StreamStarted, stream.StreamStatusNotificationsEnabled, stream.StreamStartMessage),
            (AutomaticMessageTrigger.StreamEnded, stream.StreamStatusNotificationsEnabled, stream.StreamStopMessage),
            (AutomaticMessageTrigger.StreamStatisticsReady, stream.StreamStatusNotificationsEnabled, stream.StreamEndStatsMessage),
            (AutomaticMessageTrigger.PointsRemoved, old.PunishmentEnabled, old.PunishmentMessage),
            (AutomaticMessageTrigger.PointsAdded, old.RewardEnabled, old.RewardMessage),
            (AutomaticMessageTrigger.PollStarted, polls.StartEnabled, polls.StartTemplate),
            (AutomaticMessageTrigger.PollProgress, polls.ProgressEnabled, polls.ProgressTemplate),
            (AutomaticMessageTrigger.PollEnded, polls.EndEnabled, polls.EndTemplate),
            (AutomaticMessageTrigger.PollTerminated, polls.TerminatedEnabled, polls.TerminatedTemplate),
            (AutomaticMessageTrigger.PollArchived, polls.ArchivedEnabled, polls.ArchivedTemplate),
        ];
        var importedTimers = imported.Rules.Where(rule => rule.Trigger == AutomaticMessageTrigger.Timer).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(imported.Rules.Where(rule => rule.Trigger != AutomaticMessageTrigger.Timer)
                    .Select(rule => (rule.Trigger, rule.Enabled, rule.Text)), Is.EquivalentTo(expected),
                "Legacy event settings projection differs");
            Assert.That(imported.FarewellCommandRule?.ImageId, Is.EqualTo(old.ImageFor(BotMessageKeys.Farewell)));
            Assert.That(imported.Rules.Single(rule => rule.Trigger == AutomaticMessageTrigger.PollProgress).IntervalSeconds,
                Is.EqualTo(polls.ProgressAnnounceIntervalSeconds));
            Assert.That(imported.TimersEnabled, Is.EqualTo(stream.AutoBroadcastEnabled));
            Assert.That(importedTimers.Select(rule => (rule.Id, rule.Name, rule.Enabled, rule.Text, rule.IntervalSeconds, rule.ImageId,
                    string.Join(',', rule.Conditions.Profiles),
                    rule.Destinations.Any(destination => destination.Kind == AutomaticMessageDestinationKind.Overlay))),
                Is.EqualTo(stream.Broadcasts.Select(rule =>
                    (rule.Id, rule.Name, rule.Enabled, rule.MessageTemplate, (int?)(rule.IntervalMinutes * 60), rule.OverlayImageId,
                        string.Join(',', rule.BroadcastProfileIds), rule.ShowInOverlay))));
            Assert.That(Open().Load().Rules.Select(rule => rule.Id), Is.EqualTo(imported.Rules.Select(rule => rule.Id)));
        }
    }

    [Test]
    public void Restart_DoesNotResurrectDeletedRulesOrReassignFarewell()
    {
        var store = Open();
        var original = store.Load().FarewellCommandRule!;
        var copy = original with { Id = Guid.NewGuid(), Text = "Другое прощание" };

        store.Mutate(data =>
        {
            data.Rules.RemoveAll(rule => rule.Id == original.Id);
            data.Rules.Insert(0, copy);
        });

        var reloaded = Open().Load();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.FarewellCommandRule, Is.Null);
            Assert.That(reloaded.Rules.Select(rule => rule.Id), Does.Contain(copy.Id).And.Not.Contain(original.Id));
        }
    }

    [Test]
    public void ReopeningStorePreservesExplicitChannelAndSourceChannelConditions()
    {
        var channel = new ChannelKey(StreamingPlatform.YouTube, "UC-education");
        var rule = new AutomaticMessageRule
        {
            Trigger = AutomaticMessageTrigger.ObsOutputStopped,
            ObsOutputName = "Образовательный эфир",
            Conditions = new() { SourceChannels = [channel] },
            Destinations = [new(AutomaticMessageDestinationKind.Channel, channel)],
        };
        Open().Mutate(settings => settings.Rules.Add(rule));

        var reloaded = Open().Load().Rules.Single(item => item.Id == rule.Id);
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Conditions.SourceChannels, Is.EqualTo(new[] { channel }));
            Assert.That(reloaded.Destinations.Single().Channel, Is.EqualTo(channel));
        });
    }

    [Test]
    public async Task ByeCommandUsesOnlyTheDesignatedFarewellAfterReorderDisableAndDelete()
    {
        _settings.Mutate(data =>
        {
            data.ChatMessages.FarewellEnabled = true;
            data.ChatMessages.Farewell = "До встречи, {username}";
        });
        var store = Open();
        var original = store.Load().FarewellCommandRule!;
        var copy = original with { Id = Guid.NewGuid(), Text = "Пока, {username}" };
        var command = new ByeCommand(new AudienceTracker(_settings), store);
        var context = new CommandContext
        {
            Platform = StreamingPlatform.Twitch,
            UserId = "viewer",
            DisplayName = "Зритель",
            MessageId = "message",
        };

        store.Mutate(data => data.Rules.Insert(0, copy));
        Assert.That((await command.ExecuteAsync(context, default))?.Text, Is.EqualTo("До встречи, Зритель"));
        store.Mutate(data =>
        {
            var index = data.Rules.FindIndex(rule => rule.Id == original.Id);
            data.Rules[index] = original with { Enabled = false };
        });
        Assert.That(await command.ExecuteAsync(context, default), Is.Null);

        store.Mutate(data => data.Rules.RemoveAll(rule => rule.Id == original.Id));
        Assert.That(await command.ExecuteAsync(context, default), Is.Null);
        store.Mutate(data => data.FarewellCommandRuleId = copy.Id);
        Assert.That((await command.ExecuteAsync(context, default))?.Text, Is.EqualTo("Пока, Зритель"));
    }

    [Test]
    public void InitialImport_WhenItsAtomicWriteFails_CanBeRunAgainFromUnchangedLegacySettings()
    {
        _settings.Mutate(settings => settings.ChatMessages.Farewell = "Пока, {username}");
        Directory.CreateDirectory(_rulesPath);
        Assert.That(() => Open(), Throws.InstanceOf<IOException>());
        Directory.Delete(_rulesPath);

        Assert.That(Open().Load().FarewellCommandRule?.Text, Is.EqualTo(_settings.Current.ChatMessages.Farewell));
    }

    private AutomaticMessageStore Open() => new(_settings, _polls, filePath: _rulesPath);
}

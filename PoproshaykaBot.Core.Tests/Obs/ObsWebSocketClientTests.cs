using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Tests.Twitch.EventSub;

namespace PoproshaykaBot.Core.Tests.Obs;

[TestFixture]
public sealed class ObsWebSocketClientTests
{
    [Test]
    public void NewClient_HasNullLastEventAtAndLastExchangeAt()
    {
        var timeProvider = new ManualTimeProvider();
        var client = new ObsWebSocketClient(NullLogger<ObsWebSocketClient>.Instance, timeProvider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.LastEventAt, Is.Null);
            Assert.That(client.LastExchangeAt, Is.Null);
        }
    }

    [Test]
    public void DispatchMessage_OpEvent_UpdatesLastEventAtWithoutChangingLastExchangeAt()
    {
        var timeProvider = new ManualTimeProvider();
        var client = new ObsWebSocketClient(NullLogger<ObsWebSocketClient>.Instance, timeProvider);
        ObsWebSocketEventArgs? received = null;
        client.EventReceived += (_, args) => received = args;

        var expectedTime = timeProvider.GetUtcNow();
        client.DispatchMessage("""{"op":5,"d":{"eventType":"CurrentProgramSceneChanged","eventIntent":4,"eventData":{"sceneName":"Main"}}}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.LastEventAt, Is.EqualTo(expectedTime));
            Assert.That(client.LastExchangeAt, Is.Null);
            Assert.That(received, Is.Not.Null);
            Assert.That(received!.EventType, Is.EqualTo("CurrentProgramSceneChanged"));
        }
    }

    [Test]
    public void DispatchMessage_InputVolumeMeters_UpdatesLastEventAtEvenWithoutSubscribers()
    {
        var timeProvider = new ManualTimeProvider();
        var client = new ObsWebSocketClient(NullLogger<ObsWebSocketClient>.Instance, timeProvider);

        timeProvider.Advance(TimeSpan.FromSeconds(15));
        var expectedTime = timeProvider.GetUtcNow();
        client.DispatchMessage("""{"op":5,"d":{"eventType":"InputVolumeMeters","eventIntent":65536,"eventData":{"inputs":[]}}}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.LastEventAt, Is.EqualTo(expectedTime));
            Assert.That(client.LastExchangeAt, Is.Null);
        }
    }
}

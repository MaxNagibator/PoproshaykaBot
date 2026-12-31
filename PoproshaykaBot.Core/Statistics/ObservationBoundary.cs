namespace PoproshaykaBot.Core.Statistics;

public enum ObservationBoundary
{
    None = 0,
    ChatSubscribed = 1,
    ChatAlreadySubscribed = 2,
    ChatSubscriptionEnded = 3,
    PlatformEnded = 4,
    ChannelChanged = 5,
    LastCheckpoint = 6,
    BroadcastEnded = 7,
    SessionBoundary = 8,
}

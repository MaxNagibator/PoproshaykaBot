using PoproshaykaBot.Core.Platforms;

namespace PoproshaykaBot.Core.Chat.AutomaticMessages;

public enum AutomaticMessageTrigger
{
    None = 0,
    FirstViewerMessage = 1,
    ViewerFarewell = 2,
    BotConnected = 3,
    BotDisconnecting = 4,
    StreamStarted = 5,
    StreamEnded = 6,
    StreamStatisticsReady = 7,
    PointsRemoved = 8,
    PointsAdded = 9,
    PollStarted = 10,
    PollProgress = 11,
    PollEnded = 12,
    PollTerminated = 13,
    PollArchived = 14,
    Timer = 15,
    ObsOutputStopped = 16,
}

public enum AutomaticMessageDestinationKind
{
    None = 0,
    SourceChat = 1,
    Channel = 2,
    ProfileChats = 3,
    Overlay = 4,
    ConnectedChats = 5,
}

public enum AutomaticMessageUnavailable
{
    Skip = 0,
    WaitForChat = 1,
}

public sealed record AutomaticMessageDestination(AutomaticMessageDestinationKind Kind, ChannelKey? Channel = null);

public sealed record AutomaticMessageConditions
{
    public Guid[] Profiles { get; init; } = [];
    public StreamingPlatform[] SourcePlatforms { get; init; } = [];
    public ChannelKey[] SourceChannels { get; init; } = [];
    public bool RequirePrimaryTwitchOutput { get; init; }
    public bool RequireActiveSourceChannel { get; init; }

    internal bool IsEmpty => Profiles.Length == 0 && SourcePlatforms.Length == 0
        && SourceChannels.Length == 0 && !RequirePrimaryTwitchOutput && !RequireActiveSourceChannel;
}

public sealed record AutomaticMessageRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public AutomaticMessageTrigger Trigger { get; init; }
    public string? ObsOutputName { get; init; }
    public int? IntervalSeconds { get; init; }
    public AutomaticMessageConditions Conditions { get; init; } = new();
    public string Text { get; init; } = string.Empty;
    public string? ImageId { get; init; }
    public AutomaticMessageDestination[] Destinations { get; init; } = [];
    public AutomaticMessageUnavailable Unavailable { get; init; }
    public Guid? AlternativeBlockId { get; init; }
    public bool Otherwise { get; init; }
    public bool PreserveLegacyChatComposition { get; init; }
}

public sealed record AutomaticMessageFact(
    AutomaticMessageTrigger Trigger,
    DateTimeOffset ObservedAt,
    Guid? ProfileId = null,
    ChannelKey? SourceChannel = null,
    string? SourceChatId = null,
    string? ObsOutputName = null,
    bool? PrimaryTwitchOutputActive = null,
    Guid? TimerRuleId = null,
    string? SourceStreamId = null,
    IReadOnlyDictionary<string, string>? TemplateValues = null,
    string? SubjectId = null,
    bool? SourceChannelActive = null);

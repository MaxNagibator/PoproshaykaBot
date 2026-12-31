using System.Text.Json.Serialization;

using PoproshaykaBot.Core.Chat;

namespace PoproshaykaBot.Core.Broadcast;

public sealed class AutoBroadcastSettings : BotImageSettings
{
    public static readonly Guid LegacyBroadcastId = new("7e815b61-0744-46db-9234-27f04bce34f8");

    public bool AutoBroadcastEnabled { get; set; } = false;

    public bool StreamStatusNotificationsEnabled { get; set; } = true;

    public string StreamStartMessage { get; set; } = "🔴 Стрим запущен! Начинаю рассылку.";

    public string StreamStopMessage { get; set; } = "⚫ Стрим завершен. Рассылка остановлена.";

    public string StreamEndStatsMessage { get; set; } = "📊 Стрим завершён! Длительность: {duration}, сообщений: {messages}, активных зрителей: {chatters}, пик: {peakViewers}, средний онлайн: {avgViewers}. Играли в {game}.";

    public List<ScheduledBroadcastMessage> Broadcasts { get; set; } = [CreateLegacyMessage()];

    internal static ScheduledBroadcastMessage CreateLegacyMessage() => new()
    {
        Id = LegacyBroadcastId,
        Name = "Периодическая рассылка",
        MessageTemplate = "Присылайте деняк, пожалуйста, {counter} раз прошу. https://bob217.ru/donate/",
        ShowInOverlay = true,
    };

    [JsonIgnore]
    public int BroadcastIntervalMinutes
    {
        get => LegacyMessage?.IntervalMinutes ?? 15;
        set { if (LegacyMessage is { } message) message.IntervalMinutes = value; }
    }

    [JsonIgnore]
    public string BroadcastMessageTemplate
    {
        get => LegacyMessage?.MessageTemplate ?? string.Empty;
        set { if (LegacyMessage is { } message) message.MessageTemplate = value; }
    }

    private ScheduledBroadcastMessage? LegacyMessage => Broadcasts.Find(item => item.Id == LegacyBroadcastId);
}

public sealed class ScheduledBroadcastMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Новая рассылка";
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 15;
    public string MessageTemplate { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OverlayImageId { get; set; }

    public bool ShowInOverlay { get; set; }
    [JsonIgnore]
    public bool CanSchedule => Enabled && (!string.IsNullOrWhiteSpace(MessageTemplate)
        || ShowInOverlay && OverlayImageStore.IsId(OverlayImageId));

    public Guid[] BroadcastProfileIds { get; set; } = [];

    public bool MatchesProfile(Guid? active) => BroadcastProfileIds.Length == 0
        || active is { } id && BroadcastProfileIds.Contains(id);
}

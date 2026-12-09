namespace PoproshaykaBot.Core.Broadcast;

public sealed class AutoBroadcastSettings
{
    public static readonly Guid LegacyBroadcastId = new("7e815b61-0744-46db-9234-27f04bce34f8");

    public bool AutoBroadcastEnabled { get; set; } = false;

    public bool StreamStatusNotificationsEnabled { get; set; } = true;

    public string StreamStartMessage { get; set; } = "🔴 Стрим запущен! Начинаю рассылку.";

    public string StreamStopMessage { get; set; } = "⚫ Стрим завершен. Рассылка остановлена.";

    public string StreamEndStatsMessage { get; set; } = "📊 Стрим завершён! Длительность: {duration}, сообщений: {messages}, активных зрителей: {chatters}, пик: {peakViewers}, средний онлайн: {avgViewers}. Играли в {game}.";

    public int BroadcastIntervalMinutes { get; set; } = 15;

    public string BroadcastMessageTemplate { get; set; } = "Присылайте деняк, пожалуйста, {counter} раз прошу. https://bob217.ru/donate/";

    public List<ScheduledBroadcastMessage> Broadcasts { get; set; } = [];

    public IReadOnlyList<ScheduledBroadcastMessage> GetEffectiveBroadcasts()
    {
        if (Broadcasts is { Count: > 0 })
        {
            return Broadcasts;
        }

        return
        [
            new()
            {
                Id = LegacyBroadcastId,
                Name = "Периодическая рассылка",
                Enabled = true,
                IntervalMinutes = Math.Max(1, BroadcastIntervalMinutes),
                MessageTemplate = BroadcastMessageTemplate,
                ShowInOverlay = false,
            },
        ];
    }
}

public sealed class ScheduledBroadcastMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Новая рассылка";
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 15;
    public string MessageTemplate { get; set; } = string.Empty;
    public bool ShowInOverlay { get; set; }
    public Guid? BroadcastProfileId { get; set; }
}

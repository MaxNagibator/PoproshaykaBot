namespace PoproshaykaBot.Core.Chat.AutomaticMessages;

public sealed record AutomaticMessageEvent(
    AutomaticMessageTrigger Trigger,
    string Name,
    bool HasSourceChat,
    ChatSendCategory SendCategory);

public static class AutomaticMessageCatalog
{
    public static IReadOnlyList<AutomaticMessageEvent> Events { get; } = Array.AsReadOnly<AutomaticMessageEvent>(
    [
        new(AutomaticMessageTrigger.FirstViewerMessage, "Первое сообщение зрителя", true, ChatSendCategory.Greeting),
        new(AutomaticMessageTrigger.ViewerFarewell, "Прощание со зрителями", true, ChatSendCategory.Greeting),
        new(AutomaticMessageTrigger.BotConnected, "Подключение бота", true, ChatSendCategory.Greeting),
        new(AutomaticMessageTrigger.BotDisconnecting, "Отключение бота", true, ChatSendCategory.Greeting),
        new(AutomaticMessageTrigger.StreamStarted, "Начало эфира", false, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.StreamEnded, "Окончание эфира", false, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.StreamStatisticsReady, "Итог эфира", false, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PointsRemoved, "Снятие баллов", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PointsAdded, "Начисление баллов", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PollStarted, "Начало опроса", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PollProgress, "Ход опроса", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PollEnded, "Результат опроса", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PollTerminated, "Досрочное завершение опроса", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.PollArchived, "Архивирование опроса", true, ChatSendCategory.EventNotification),
        new(AutomaticMessageTrigger.Timer, "По таймеру", false, ChatSendCategory.ScheduledBroadcast),
        new(AutomaticMessageTrigger.ObsOutputStopped, "Остановка выхода OBS", true, ChatSendCategory.EventNotification),
    ]);

    public static AutomaticMessageEvent? Find(AutomaticMessageTrigger trigger) =>
        Events.FirstOrDefault(entry => entry.Trigger == trigger);
}

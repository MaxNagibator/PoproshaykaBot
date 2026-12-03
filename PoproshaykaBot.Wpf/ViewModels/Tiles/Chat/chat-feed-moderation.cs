using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    [RelayCommand(CanExecute = nameof(CanDeletePlatformMessage))]
    private Task DeletePlatformMessageAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken) =>
        ModerateAsync(message, ChatModerationRequestKind.Delete, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanTimeoutChatUser))]
    private Task TimeoutChatUserAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken) =>
        ModerateAsync(message, ChatModerationRequestKind.Timeout, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanBanChatUser))]
    private Task BanChatUserAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken) =>
        ModerateAsync(message, ChatModerationRequestKind.Ban, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanPinTwitchMessage))]
    private Task PinTwitchMessageAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken) =>
        ModerateAsync(message, ChatModerationRequestKind.Pin, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanUnpinTwitchMessage))]
    private Task UnpinTwitchMessageAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken) =>
        ModerateAsync(message, ChatModerationRequestKind.Unpin, cancellationToken);

    private bool CanPinTwitchMessage(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Pin);

    private bool CanUnpinTwitchMessage(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Unpin);

    private bool CanDeletePlatformMessage(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Delete);

    private bool CanTimeoutChatUser(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Timeout);

    private bool CanBanChatUser(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Ban);

    private bool CanModerate(ChatFeedMessageItemViewModel? message, ChatModerationRequestKind kind) =>
        message is not null
        && (kind is ChatModerationRequestKind.Timeout or ChatModerationRequestKind.Ban || message.MessageType != ChatMessageType.ChannelActivity)
        && _moderation?.CanApply(ModerationTarget(message), kind) == true;

    private static ChatModerationTarget ModerationTarget(ChatFeedMessageItemViewModel message) =>
        new(new ChannelKey(message.Platform, message.Key.ChannelId), message.Channel, message.ChatSessionId, message.UserId, message.Key.MessageId);

    private async Task ModerateAsync(ChatFeedMessageItemViewModel? message, ChatModerationRequestKind kind, CancellationToken cancellationToken)
    {
        if (message is null || _moderation is null || _dialogService is null)
        {
            return;
        }

        var target = ModerationTarget(message);
        if (!CanModerate(message, kind))
        {
            _dialogService.Info("Модерация чата", "Проверьте выбранный канал и права аккаунта.");
            return;
        }

        var operation = kind switch
        {
            ChatModerationRequestKind.Delete => "Удалить сообщение",
            ChatModerationRequestKind.Timeout => "Выдать тайм-аут на 10 минут",
            ChatModerationRequestKind.Pin => "Закрепить сообщение до конца эфира",
            ChatModerationRequestKind.Unpin => "Снять закреп сообщения",
            _ => "Забанить пользователя в чате",
        };
        var question = $"{operation} для «{message.DisplayName}» в чате {message.PlatformDisplayName} канала «{message.Channel}»?";
        if (kind == ChatModerationRequestKind.Pin)
        {
            question += " Текущий закреп будет заменён.";
        }

        if (!_dialogService.ConfirmWarning("Модерация чата", question))
        {
            return;
        }

        try
        {
            var result = await _moderation.ApplyAsync(target, kind, cancellationToken);
            _dialogService.Info("Модерация чата", DescribeChatAction(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.ChatTileModerationFailed(ex);
            _dialogService.Warning("Модерация чата", "Подтверждение площадки не получено.");
        }
    }

    private static string DescribeChatAction(ChatModerationOutcome result) => result switch
    {
        ChatModerationOutcome.Confirmed => "Площадка подтвердила действие.",
        ChatModerationOutcome.QuotaExhausted => "Квота площадки исчерпана.",
        ChatModerationOutcome.Unavailable => "Канал или права аккаунта изменились. Проверьте настройки.",
        _ => "Площадка отклонила действие.",
    };
}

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

    private bool CanDeletePlatformMessage(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Delete);

    private bool CanTimeoutChatUser(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Timeout);

    private bool CanBanChatUser(ChatFeedMessageItemViewModel? message) => CanModerate(message, ChatModerationRequestKind.Ban);

    private bool CanModerate(ChatFeedMessageItemViewModel? message, ChatModerationRequestKind kind) =>
        message is not null
        && (kind != ChatModerationRequestKind.Delete || message.MessageType != ChatMessageType.ChannelActivity)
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
            _ => "Забанить пользователя в чате",
        };
        if (!_dialogService.ConfirmWarning("Модерация чата",
                $"{operation} для «{message.DisplayName}» в чате {message.PlatformDisplayName} канала «{message.Channel}»?"))
        {
            return;
        }

        try
        {
            var result = await _moderation.ApplyAsync(target, kind, cancellationToken);
            var notice = result switch
            {
                ChatModerationOutcome.Confirmed => "Площадка подтвердила действие.",
                ChatModerationOutcome.QuotaExhausted => "Квота площадки исчерпана.",
                ChatModerationOutcome.Unavailable => "Канал или права аккаунта изменились. Проверьте настройки.",
                _ => "Площадка отклонила действие.",
            };
            _dialogService.Info("Модерация чата", notice);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.ChatTileModerationFailed(ex);
            _dialogService.Warning("Модерация чата", "Подтверждение площадки не получено.");
        }
    }
}

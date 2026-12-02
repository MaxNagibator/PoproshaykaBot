using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Twitch.Helix;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    private readonly PollsTileViewModel? _pollsTile;

    public IAsyncRelayCommand? StartTwitchPollCommand => _pollsTile?.CreateAdHocCommand;
    public IAsyncRelayCommand? StartTwitchPollFromProfileCommand => _pollsTile?.CreateFromProfileCommand;

    [RelayCommand]
    private void OpenTwitchChatActions() => OpenTwitchPage("https://www.twitch.tv/moderator/", string.Empty);

    [RelayCommand]
    private void OpenTwitchStreamManager() => OpenTwitchPage("https://dashboard.twitch.tv/u/", "/stream-manager");

    private void OpenTwitchPage(string prefix, string suffix)
    {
        var channel = _channelCatalog?.GetActiveChannel(StreamingPlatform.Twitch);
        var login = channel?.Handle.TrimStart('@');
        if (channel is not null && string.IsNullOrWhiteSpace(login))
        {
            login = _platformRegistry?.Find(StreamingPlatform.Twitch)?.ConfiguredChannel;
        }

        if (string.IsNullOrWhiteSpace(login))
        {
            _dialogService?.Info("Twitch", "Выберите канал Twitch с указанным именем.");
            return;
        }

        OpenMessageLink(new Uri($"{prefix}{Uri.EscapeDataString(login)}{suffix}"));
    }

    [RelayCommand]
    private void OpenYouTubeLiveChat() => OpenYouTubePage("https://www.youtube.com/watch?v=", string.Empty);

    [RelayCommand]
    private void OpenYouTubeStudioChat() => OpenYouTubePage("https://studio.youtube.com/video/", "/livestreaming");

    private void OpenYouTubePage(string prefix, string suffix)
    {
        var channel = _channelCatalog?.GetActiveChannel(StreamingPlatform.YouTube);
        var stream = _platformRegistry?.Find(StreamingPlatform.YouTube)?.StreamStatus.CurrentStream;
        if (channel is null || stream is not { Id.Length: > 0 } || stream.UserId != channel.ChannelId)
        {
            _dialogService?.Info("YouTube", "Панель чата доступна во время эфира выбранного канала.");
            return;
        }

        OpenMessageLink(new Uri($"{prefix}{Uri.EscapeDataString(stream.Id)}{suffix}"));
    }

    [RelayCommand]
    private Task ShowTwitchChatModesAsync(CancellationToken cancellationToken) =>
        WithTwitchChannelAsync("Режимы чата Twitch", async (requests, channel) =>
        {
            var settings = await requests.GetTwitchChatSettingsAsync(channel, cancellationToken);
            return settings is null ? "Режимы чата недоступны. Проверьте авторизацию канала." : DescribeChatModes(settings);
        });

    [RelayCommand]
    private Task ToggleTwitchChatModeAsync(HelixChatMode mode, CancellationToken cancellationToken) =>
        WithTwitchChannelAsync("Режимы чата Twitch", async (requests, channel) =>
        {
            var settings = await requests.GetTwitchChatSettingsAsync(channel, cancellationToken);
            if (settings is null)
            {
                return "Проверьте права аккаунта и подключение к Twitch.";
            }

            var active = _channelCatalog?.GetActiveChannel(StreamingPlatform.Twitch);
            if (active?.Key != channel)
            {
                return null;
            }

            var (name, enabled) = mode switch
            {
                HelixChatMode.EmoteOnly => ("Только эмоты", settings.EmoteOnly),
                HelixChatMode.FollowersOnly => ("Только для фолловеров", settings.FollowersOnly),
                HelixChatMode.SubscribersOnly => ("Только для подписчиков", settings.SubscribersOnly),
                HelixChatMode.Slow => ("Медленный режим", settings.Slow),
                HelixChatMode.Unique => ("Уникальные сообщения", settings.Unique),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };
            var verb = enabled ? "Выключить" : "Включить";
            var label = active.DisplayName.Length > 0 ? active.DisplayName : channel.ChannelId;
            if (_dialogService?.ConfirmWarning("Режимы чата Twitch", $"{verb} режим «{name}» в чате «{label}»?") != true)
            {
                return null;
            }

            var updated = await requests.SetTwitchChatModeAsync(channel, mode, !enabled, cancellationToken);
            return updated is null ? "Изменение не подтверждено. Проверьте право управления чатом." : DescribeChatModes(updated);
        });

    [RelayCommand]
    private Task ShowTwitchAutoModAsync(CancellationToken cancellationToken) =>
        WithTwitchChannelAsync("AutoMod Twitch", async (requests, channel) =>
        {
            var settings = await requests.GetTwitchAutoModAsync(channel, cancellationToken);
            if (settings is null)
            {
                return "Настройки AutoMod недоступны. Проверьте право их чтения.";
            }

            return settings.OverallLevel is { } level ? $"Общий уровень AutoMod — {level} из 4."
                : "Уровни фильтрации AutoMod от 0 до 4.\n"
                + $"Агрессия — {settings.Aggression}\nТравля — {settings.Bullying}\nРугань — {settings.Swearing}\n"
                + $"Дискриминация по инвалидности — {settings.Disability}\n"
                + $"Дискриминация по полу или ориентации — {settings.SexualitySexOrGender}\n"
                + $"Женоненавистничество — {settings.Misogyny}\n"
                + $"Дискриминация по расе, этничности или религии — {settings.RaceEthnicityOrReligion}\n"
                + $"Термины сексуального характера — {settings.SexBasedTerms}";
        });

    [RelayCommand]
    private Task ShowTwitchPredictionAsync(CancellationToken cancellationToken) =>
        WithTwitchChannelAsync("Предсказания Twitch", async (requests, channel) =>
        {
            var prediction = await requests.GetTwitchPredictionAsync(channel, cancellationToken);
            if (prediction is null)
            {
                return "Предсказаний нет или аккаунту недоступно их чтение.";
            }

            var state = prediction.Status switch
            {
                "ACTIVE" => "Принимает ставки",
                "LOCKED" => "Приём ставок завершён",
                "RESOLVED" => "Подведён итог",
                "CANCELED" => "Отменено",
                _ => "Состояние неизвестно",
            };
            var choices = (prediction.Outcomes ?? []).Select(option => option.Users is { } users
                ? $"{option.Title} · участников: {users}"
                : option.Title);
            return $"{prediction.Title}\n{state}\n{string.Join(Environment.NewLine, choices)}";
        });

    private async Task WithTwitchChannelAsync(string title, Func<ChatModerationRequests, ChannelKey, Task<string?>> run)
    {
        if (_moderation is null || _dialogService is null || _channelCatalog?.GetActiveChannel(StreamingPlatform.Twitch) is not { } channel)
        {
            _dialogService?.Info(title, "Выберите канал Twitch.");
            return;
        }

        try
        {
            var result = await run(_moderation, channel.Key);
            if (result is not null && _channelCatalog.GetActiveChannel(StreamingPlatform.Twitch)?.Key == channel.Key)
            {
                _dialogService.Info(title, result);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.ChatTilePlatformActionFailed(ex);
            _dialogService.Warning(title, "Twitch не подтвердил запрос. Проверьте права аккаунта и подключение.");
        }
    }

    private static string DescribeChatModes(HelixChatSettings settings)
    {
        var enabled = new List<string>();
        if (settings.EmoteOnly) enabled.Add("Только эмоты");
        if (settings.FollowersOnly) enabled.Add(settings.FollowerMinutes is > 0 and var minutes
            ? $"Только для фолловеров от {minutes} мин." : "Только для фолловеров");
        if (settings.SubscribersOnly) enabled.Add("Только для подписчиков");
        if (settings.Slow) enabled.Add(settings.SlowSeconds is > 0 and var seconds
            ? $"Медленный режим · {seconds} с" : "Медленный режим");
        if (settings.Unique) enabled.Add("Уникальные сообщения");
        return enabled.Count > 0 ? string.Join(Environment.NewLine, enabled) : "Дополнительные режимы чата выключены.";
    }

    [RelayCommand]
    private async Task StartYouTubePollAsync(CancellationToken cancellationToken)
    {
        if (_dialogService is null || _moderation is null)
        {
            return;
        }

        if (_moderation.GetYouTubePollTarget() is not { } target)
        {
            _dialogService.Info("Опрос YouTube", "Выберите эфир с чатом и подключите аккаунт владельца канала с правом отправки.");
            return;
        }

        var dialog = new YouTubePollDialogViewModel(target.Label);
        if (await _dialogService.ShowAsync(dialog))
        {
            await RunYouTubePollActionAsync(() => _moderation.CreateYouTubePollAsync(target, dialog.Question.Trim(),
                dialog.Choices, cancellationToken));
        }
    }

    [RelayCommand(CanExecute = nameof(CanEndYouTubePoll))]
    private async Task EndYouTubePollAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken)
    {
        if (_dialogService is not null && _moderation is not null && message?.ActivePollId is { } id
            && _moderation.GetYouTubePollTarget() is { } target && PollMatchesTarget(message, target)
            && _dialogService.ConfirmWarning("Опрос YouTube", $"Завершить опрос в чате «{target.Label}»?\n{message.MessageText}"))
        {
            await RunYouTubePollActionAsync(() => _moderation.CloseYouTubePollAsync(target, id, cancellationToken));
        }
    }

    private bool CanEndYouTubePoll(ChatFeedMessageItemViewModel? message) =>
        message is { HasActiveYouTubePoll: true } && _moderation?.GetYouTubePollTarget() is { } target && PollMatchesTarget(message, target);

    private static bool PollMatchesTarget(ChatFeedMessageItemViewModel message, YouTubePollTarget target) =>
        message.Platform == target.Channel.Platform && message.Key.ChannelId == target.Channel.ChannelId
        && message.ChatSessionId == target.LiveChatId;

    private async Task RunYouTubePollActionAsync(Func<Task<ChatModerationOutcome>> run)
    {
        try
        {
            _dialogService?.Info("Опрос YouTube", DescribeChatAction(await run()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.ChatTilePlatformActionFailed(ex);
            _dialogService?.Warning("Опрос YouTube", "YouTube не подтвердил запрос. Проверьте подключение и повторите.");
        }
    }
}

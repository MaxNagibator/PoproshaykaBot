using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    private readonly Dictionary<ChatComposeAddress, (string Text, ChatFeedMessageItemViewModel? Reply, OverlayImageChoice? Image)> _drafts = [];

    [ObservableProperty]
    private bool _isComposerOpen;

    [ObservableProperty]
    private IReadOnlyList<ChatComposeTarget> _composeTargets = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendDraftCommand))]
    [NotifyPropertyChangedFor(nameof(HasComposeTarget))]
    [NotifyPropertyChangedFor(nameof(IsBotComposeTarget))]
    private ChatComposeTarget? _selectedComposeTarget;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendDraftCommand))]
    private string _draftText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReplyTarget))]
    private ChatFeedMessageItemViewModel? _replyTarget;

    [ObservableProperty]
    private string _deliveryNotice = "Для отправки подключите чат и настройте аккаунт на выбранном канале.";

    [ObservableProperty]
    private IReadOnlyList<string> _composeSuggestions = [];

    [ObservableProperty]
    private OverlayImageChoice? _draftImage;

    public bool IsBotComposeTarget => SelectedComposeTarget?.Address.Account.Role == PlatformAuthRole.Bot;

    public bool HasComposeTarget => SelectedComposeTarget is not null;

    public bool HasReplyTarget => ReplyTarget is not null;

    [RelayCommand]
    private void ToggleComposer()
    {
        IsComposerOpen = !IsComposerOpen;
        if (IsComposerOpen)
        {
            RefreshComposeTargets();
        }
    }

    private void RefreshComposeTargets()
    {
        var targets = EnumerateComposeTargets().ToArray();
        if (ComposeTargets.SequenceEqual(targets))
        {
            return;
        }

        var selected = SelectedComposeTarget?.Address;
        ComposeTargets = targets;
        SelectedComposeTarget = targets.FirstOrDefault(target => target.Address == selected)
            ?? targets.FirstOrDefault(target => target.Address.Channel.Platform == SelectedPlatformFilter?.Platform)
            ?? targets.FirstOrDefault();
        if (SelectedComposeTarget is null)
        {
            DeliveryNotice = "Для отправки подключите чат и настройте аккаунт на выбранном канале.";
        }
    }

    private IEnumerable<ChatComposeTarget> EnumerateComposeTargets()
    {
        if (_platformRegistry is null || _channelCatalog is null)
        {
            yield break;
        }

        foreach (var platform in _platformRegistry.All)
        {
            var channel = _channelCatalog.GetActiveChannel(platform.Id);
            if (!platform.IsEnabled || !platform.IsConnected || platform.AccountMessenger is not { } messenger
                || channel is null)
            {
                continue;
            }

            var streamId = platform.Id == StreamingPlatform.YouTube ? platform.StreamStatus.CurrentStream?.Id : null;
            if (platform.Id == StreamingPlatform.YouTube && string.IsNullOrWhiteSpace(streamId))
            {
                continue;
            }

            var accounts = _accountDirectories.FirstOrDefault(directory => directory.Platform == platform.Id)?.ListAccounts() ?? [];
            foreach (var role in new[] { PlatformAuthRole.Bot, PlatformAuthRole.Broadcaster })
            {
                if (channel.GetAccountAssignment(role) is not { IsVerified: true } assignment)
                {
                    continue;
                }

                var account = new ChatSenderAccount(assignment.Account.AccountId, role, assignment.ContextId);
                if (!messenger.CanSendAs(account))
                {
                    continue;
                }

                var channelName = channel.DisplayName.Length > 0 ? channel.DisplayName : channel.ChannelId;
                var accountName = accounts.FirstOrDefault(profile => profile.Key == assignment.Account)?.DisplayName ?? account.AccountId;
                var roleName = role == PlatformAuthRole.Bot ? "бот" : "стример";
                yield return new(new(assignment.Channel, streamId, account), $"{platform.DisplayName} · {channelName} · {accountName} ({roleName})");
            }
        }
    }

    partial void OnSelectedComposeTargetChanged(ChatComposeTarget? oldValue, ChatComposeTarget? newValue)
    {
        if (oldValue?.Address == newValue?.Address)
        {
            return;
        }

        if (oldValue is not null)
        {
            _drafts[oldValue.Address] = (DraftText, ReplyTarget, DraftImage);
        }

        var draft = newValue is not null ? _drafts.GetValueOrDefault(newValue.Address) : default;
        DraftImage = draft.Image;
        ReplyTarget = draft.Reply;
        DraftText = draft.Text ?? string.Empty;
        DeliveryNotice = string.Empty;
        RefreshComposeSuggestions();
    }

    partial void OnDraftTextChanged(string value) => RefreshComposeSuggestions();

    private bool CanSendDraft => HasComposeTarget && !string.IsNullOrWhiteSpace(DraftText);

    [RelayCommand(CanExecute = nameof(CanSendDraft))]
    private async Task SendDraftAsync()
    {
        if (SelectedComposeTarget is not { } target || string.IsNullOrWhiteSpace(DraftText)
            || _platformRegistry?.Find(target.Address.Channel.Platform)?.AccountMessenger is not { } messenger)
        {
            return;
        }

        var image = IsBotComposeTarget ? DraftImage : null;
        var text = DraftText;
        var reply = ReplyTarget;
        if (reply is not null && new ChannelKey(reply.Platform, reply.Key.ChannelId) != target.Address.Channel)
        {
            DeliveryNotice = "Адрес ответа изменился. Черновик сохранён.";
            return;
        }

        if (!EnumerateComposeTargets().Any(option => option.Address == target.Address))
        {
            RefreshComposeTargets();
            DeliveryNotice = "Канал или аккаунт изменился. Черновик сохранён для прежнего адреса.";
            return;
        }

        DeliveryNotice = "Отправляю…";
        try
        {
            var address = target.Address;
            var mark = CommandResponseMark.ForImage("manual", image?.Commit());
            var result = await messenger.SendToAsync(address.Account, address.Channel, address.StreamId, text, reply?.Key.MessageId, mark);
            if (result.DeliveryStatus == ChatDeliveryStatus.Sent)
            {
                if (SelectedComposeTarget?.Address == address && DraftText == text && ReplyTarget == reply && DraftImage == image)
                {
                    DraftImage = null;
                    DraftText = string.Empty;
                    ReplyTarget = null;
                }
                else if (_drafts.TryGetValue(address, out var saved) && saved.Text == text && saved.Reply == reply && saved.Image == image)
                {
                    _drafts.Remove(address);
                }
            }

            var notice = DescribeDelivery(result);
            DeliveryNotice = SelectedComposeTarget?.Address == address ? notice : $"{target.Label}. {notice}";
        }
        catch (Exception ex)
        {
            _logger?.ChatTileSendFailed(ex);
            DeliveryNotice = "Доставка не подтверждена. Черновик сохранён.";
        }
    }

    private static string DescribeDelivery(ChatAccountSendResult result)
    {
        if (result.DeliveryStatus == ChatDeliveryStatus.Sent)
        {
            return "Сообщение отправлено.";
        }

        if (result.SentParts > 0)
        {
            return $"Отправлено частей: {result.SentParts}. Полный текст сохранён в черновике.";
        }

        var issue = result.DeliveryStatus switch
        {
            ChatDeliveryStatus.AuthorizationRequired => "проверьте вход и права аккаунта",
            ChatDeliveryStatus.Rejected => "площадка отклонила сообщение",
            ChatDeliveryStatus.Unconfirmed => "площадка не подтвердила доставку",
            ChatDeliveryStatus.ChatUnavailable => "чат больше недоступен",
            ChatDeliveryStatus.QuotaExhausted => "квота площадки исчерпана",
            ChatDeliveryStatus.ObserverMode => "включён режим наблюдателя",
            _ when result.EnqueueResult == ChatEnqueueResult.AuthorizationRequired => "проверьте вход и права аккаунта",
            _ => ChatEnqueueResults.DescribeRefusal(result.EnqueueResult),
        };
        return $"Сообщение не отправлено: {issue}.";
    }

    [RelayCommand]
    private void StartReply(ChatFeedMessageItemViewModel? message)
    {
        if (message is not { CanReplyInThread: true } || string.IsNullOrWhiteSpace(message.Key.MessageId))
        {
            return;
        }

        IsComposerOpen = true;
        RefreshComposeTargets();
        var channel = new ChannelKey(message.Platform, message.Key.ChannelId);
        var target = SelectedComposeTarget?.Address.Channel == channel
            ? SelectedComposeTarget
            : ComposeTargets.FirstOrDefault(option => option.Address.Channel == channel);
        if (target is null)
        {
            DeliveryNotice = "Для ответа подключите чат этого канала и проверьте аккаунт.";
            return;
        }

        SelectedComposeTarget = target;
        ReplyTarget = message;
    }

    [RelayCommand]
    private void ClearReplyTarget() => ReplyTarget = null;

    private void RefreshComposeSuggestions()
    {
        if (SelectedComposeTarget is not { } target || GetCompletionWord() is not { Length: > 0 } word)
        {
            ComposeSuggestions = [];
            return;
        }

        var channel = target.Address.Channel;
        IEnumerable<string> suggestions = word[0] switch
        {
            '@' => _allItems.OfType<ChatFeedMessageItemViewModel>()
                .Where(message => message.Platform == channel.Platform && message.Key.ChannelId == channel.ChannelId)
                .Select(message => "@" + message.DisplayName.TrimStart('@')),
            ':' => _platformRegistry?.Find(channel.Platform)?.Decorations.GetEmoteNames(channel.ChannelId)
                .Select(name => ":" + name) ?? [],
            _ => [],
        };
        ComposeSuggestions = suggestions.Where(name => name.StartsWith(word, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private string GetCompletionWord()
    {
        var start = DraftText.Length;
        while (start > 0 && !char.IsWhiteSpace(DraftText[start - 1]))
        {
            start--;
        }

        return DraftText[start..];
    }

    [RelayCommand]
    private void ApplyComposeSuggestion(string? suggestion)
    {
        if (suggestion is null || !ComposeSuggestions.Contains(suggestion, StringComparer.Ordinal))
        {
            return;
        }

        var value = suggestion.StartsWith(':') ? suggestion[1..] : suggestion;
        DraftText = DraftText[..^GetCompletionWord().Length] + value + " ";
    }

    public sealed record ChatComposeAddress(ChannelKey Channel, string? StreamId, ChatSenderAccount Account);

    public sealed record ChatComposeTarget(ChatComposeAddress Address, string Label);
}

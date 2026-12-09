using CommunityToolkit.Mvvm.ComponentModel;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Users;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    [ObservableProperty]
    private bool _animateEmotes;

    [ObservableProperty]
    private bool _isDarkTheme;

    partial void OnAnimateEmotesChanged(bool value) => PersistBool(SettingsKeys.ChatFeedAnimateEmotes, value);

    private void UpdateMessageItem(ChatFeedMessageItemViewModel item, ChatMessageData entry)
    {
        item.MessageText = entry.Message;
        item.ReplyContext = entry.Reply;
        item.ActivityLabel = entry.ActivityLabel;
        item.ActivePollId = entry.ActivePollId;
        var assets = new List<ChatFeedBadge>();
        var displayed = new HashSet<string>(StringComparer.Ordinal);
        if (entry.IsBot)
        {
            AddBadge("bot", "1");
        }

        foreach (var badge in entry.Badges)
        {
            AddBadge(badge.Key, badge.Value);
        }

        if (entry.Status.HasFlag(UserStatus.Broadcaster))
        {
            AddBadge("broadcaster", "1");
        }

        if (entry.Status.HasFlag(UserStatus.Moderator))
        {
            AddBadge("moderator", "1");
        }

        if (entry.Status.HasFlag(UserStatus.Vip))
        {
            AddBadge("vip", "1");
        }

        if (entry.Status.HasFlag(UserStatus.Subscriber) && !entry.Badges.Exists(badge => badge.Key == "founder"))
        {
            AddBadge("subscriber", "1");
        }

        item.Artwork = new(entry.Emotes, assets, entry.AvatarUrl, _imageProvider);
        ApplyMessageImage(item);

        void AddBadge(string type, string version)
        {
            if (!displayed.Add(type))
            {
                return;
            }

            var label = type switch
            {
                "bot" => "Бот",
                "broadcaster" => "Стример",
                "moderator" => "Мод",
                "vip" => "VIP",
                "subscriber" => entry.Platform == StreamingPlatform.YouTube ? "Участник" : "Подписчик",
                "founder" => "Основатель",
                "verified" => "Проверен",
                "bits" => "Bits",
                _ => "Значок",
            };
            assets.Add(new(label, entry.BadgeUrls.GetValueOrDefault($"{type}/{version}")));
        }
    }
}

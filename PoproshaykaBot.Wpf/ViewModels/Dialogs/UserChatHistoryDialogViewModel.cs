using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Wpf.ViewModels.Tiles;

namespace PoproshaykaBot.Wpf.ViewModels.Dialogs;

public sealed partial class UserChatHistoryDialogViewModel(string author, MultiplatformChatTileViewModel feed) : IDialogViewModel
{
    public string Title => $"Сообщения пользователя «{author}»";

    public MultiplatformChatTileViewModel Feed => feed;

    public event EventHandler<bool>? RequestClose;

    [RelayCommand]
    private void Close() => RequestClose?.Invoke(this, false);
}

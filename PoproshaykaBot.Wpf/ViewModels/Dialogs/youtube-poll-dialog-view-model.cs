using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PoproshaykaBot.Wpf.ViewModels.Dialogs;

public sealed partial class YouTubePollDialogViewModel(string channel) : ObservableObject, IDialogViewModel, IAcceptableDialog
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private string _question = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private string _options = string.Empty;

    public string Destination => $"YouTube · {channel}";
    public string DialogTitle => "Новый опрос";
    public string[] Choices => Options.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public event EventHandler<bool>? RequestClose;

    public bool TryAccept()
    {
        if (!CanCreate())
        {
            return false;
        }

        Create();
        return true;
    }

    private bool CanCreate() => !string.IsNullOrWhiteSpace(Question) && Choices.Length is >= 2 and <= 4;

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private void Create() => RequestClose?.Invoke(this, true);

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, false);
}

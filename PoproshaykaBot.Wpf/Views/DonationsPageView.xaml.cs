using System.Windows.Controls;
using KeepShell.Views;
using PoproshaykaBot.Wpf.ViewModels;

namespace PoproshaykaBot.Wpf.Views;

public partial class DonationsPageView : UserControl, IView<DonationsPageViewModel>
{
    public DonationsPageView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is DonationsPageViewModel page) _ = page.LoadAsync();
        };
    }

}

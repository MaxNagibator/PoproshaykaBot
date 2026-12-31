using PoproshaykaBot.Wpf.ViewModels.Settings;
using System.Windows;
using System.Windows.Controls;

namespace PoproshaykaBot.Wpf.Views.Settings;

public partial class McpSettingsSectionView : UserControl, IView<McpSettingsSectionViewModel>
{
    private Window? _window;

    public McpSettingsSectionView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                MaskSecrets();
            }
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window is not null)
        {
            _window.Deactivated += OnWindowDeactivated;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_window is not null)
        {
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
        }

        MaskSecrets();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => MaskSecrets();

    private void MaskSecrets()
    {
        RevealMcpToken.IsChecked = false;
        RevealMcpSnippet.IsChecked = false;
    }
}

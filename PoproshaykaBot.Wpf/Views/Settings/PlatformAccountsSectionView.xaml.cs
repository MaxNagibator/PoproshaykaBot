using System.Windows.Controls;
using System.Windows;
using System.Windows.Controls.Primitives;
using KeepShell.Bootstrap;
using KeepShell.Views;
using PoproshaykaBot.Wpf.ViewModels.Settings;

namespace PoproshaykaBot.Wpf.Views.Settings;

public partial class PlatformAccountsSectionView : UserControl, IView<PlatformAccountsSectionViewModel>
{
    private const double TwoColumnWidth = 760;
    private static readonly DependencyPropertyKey CanFitTwoColumnsPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(CanFitTwoColumns), typeof(bool), typeof(PlatformAccountsSectionView), new PropertyMetadata(false));

    public static readonly DependencyProperty CanFitTwoColumnsProperty = CanFitTwoColumnsPropertyKey.DependencyProperty;

    public bool CanFitTwoColumns => (bool)GetValue(CanFitTwoColumnsProperty);

    public PlatformAccountsSectionView()
    {
        InitializeComponent();
        AccountCards.SizeChanged += (_, _) => UpdateAccountLayout();
        Loaded += (_, _) =>
        {
            FontScaleManager.Changed -= OnFontScaleChanged;
            FontScaleManager.Changed += OnFontScaleChanged;
            UpdateAccountLayout();
        };
        Unloaded += (_, _) => FontScaleManager.Changed -= OnFontScaleChanged;
    }

    private void OnFontScaleChanged(object? sender, double _) => UpdateAccountLayout();

    private void UpdateAccountLayout() =>
        SetValue(CanFitTwoColumnsPropertyKey, AccountCards.ActualWidth >= TwoColumnWidth * FontScaleManager.Current);

    private void OnLoginMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
}

using KeepShell.Bootstrap;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Views;

public partial class MainWindow : Window
{
    private static readonly WindowPlacementKeys WindowKeys = new(
        SettingsKeys.WindowLeft, SettingsKeys.WindowTop, SettingsKeys.WindowWidth,
        SettingsKeys.WindowHeight, SettingsKeys.WindowMaximized);

    private readonly ShellViewModel _viewModel;
    private readonly ISettingsStore _settings;
    private readonly HashSet<ItemContainerGenerator> _navGenerators = [];
    private bool _closeConfirmed;
    private bool _closingInProgress;
    private bool _navAutomationRefreshPending;

    public MainWindow(ShellViewModel viewModel, ISettingsStore settings, DashboardLayoutStore layoutStore)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settings = settings;
        DataContext = viewModel;

        WindowChromeTheming.Attach(this);

        Loaded += OnMainWindowLoaded;
        Unloaded += OnMainWindowUnloaded;
        Closed += OnMainWindowClosed;
        SizeChanged += OnMainWindowSizeChanged;
        FontScaleManager.Changed += OnFontScaleChanged;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;

        ImportWinFormsPlacement(layoutStore);

        if (!App.IsGallery)
        {
            WindowPlacement.Restore(this, _settings, WindowKeys);
        }
    }

    private void ImportWinFormsPlacement(DashboardLayoutStore layoutStore)
    {
        if (App.IsHeadless)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_settings.GetStringValue(SettingsKeys.WindowWidth)))
        {
            return;
        }

        if (layoutStore.LoadMainWindow() is not { Width: > 0, Height: > 0 } saved)
        {
            return;
        }

        // TODO: масштаб берётся системный – на конфигурации со смешанным DPI окно приедет по
        //  масштабу основного монитора; уточнять, когда пройдёт прогон на такой машине
        var bounds = WinFormsPlacementImport.ToDeviceIndependent(saved, WinFormsPlacementImport.GetSystemScale());

        _settings.SetDouble(SettingsKeys.WindowLeft, bounds.X);
        _settings.SetDouble(SettingsKeys.WindowTop, bounds.Y);
        _settings.SetDouble(SettingsKeys.WindowWidth, bounds.Width);
        _settings.SetDouble(SettingsKeys.WindowHeight, bounds.Height);
        _settings.SetBool(SettingsKeys.WindowMaximized, saved.Maximized);
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed || App.IsFatalShutdown || App.IsGallery)
        {
            return;
        }

        e.Cancel = true;

        if (_closingInProgress)
        {
            return;
        }

        _closingInProgress = true;
        try
        {
            if (await _viewModel.RequestCloseAsync())
            {
                if (!App.IsHeadless)
                {
                    WindowPlacement.Save(this, _settings, WindowKeys);
                }

                if (Application.Current is App app)
                {
                    await Task.WhenAll(app.StopStartupWorkBeforeExitAsync(), app.StopMcpBeforeExitAsync());
                }

                _closeConfirmed = true;
                _ = Dispatcher.BeginInvoke(() => Close());
            }
        }
        finally
        {
            _closingInProgress = false;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsDisconnectConfirmationArmed)
        {
            _viewModel.CancelDisconnectConfirmationCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        UpdateAutoNavCollapse();
        ApplyNavigationAutomationIds();
    }

    private void OnMainWindowUnloaded(object sender, RoutedEventArgs e)
    {
        DetachNavigationAutomationIds();
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnMainWindowClosed;
        FontScaleManager.Changed -= OnFontScaleChanged;
    }

    private void OnMainWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            UpdateAutoNavCollapse(e.NewSize.Width);
        }
    }

    private void OnFontScaleChanged(object? sender, double scale)
    {
        if (IsLoaded && WindowState != WindowState.Minimized && ActualWidth > 0)
        {
            _viewModel.UpdateAutoNavCollapse(ActualWidth, scale);
        }
    }

    private void UpdateAutoNavCollapse(double? width = null)
    {
        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        var targetWidth = width ?? ActualWidth;
        if (targetWidth > 0)
        {
            _viewModel.UpdateAutoNavCollapse(targetWidth, FontScaleManager.Current);
        }
    }

    private void OnNavigationContainersStatusChanged(object? sender, EventArgs e)
    {
        if (sender is ItemContainerGenerator { Status: GeneratorStatus.ContainersGenerated })
        {
            ScheduleNavigationAutomationIds();
        }
    }

    private void ScheduleNavigationAutomationIds()
    {
        if (_navAutomationRefreshPending)
        {
            return;
        }

        _navAutomationRefreshPending = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _navAutomationRefreshPending = false;
            if (IsLoaded)
            {
                ApplyNavigationAutomationIds();
            }
        }, DispatcherPriority.Loaded);
    }

    private void ApplyNavigationAutomationIds()
    {
        if (FindSectionsItemsControl(this) is not { } sectionsItems)
        {
            return;
        }

        ApplyNavigationAutomationIdsRecursive(sectionsItems);
    }

    private void ApplyNavigationAutomationIdsRecursive(DependencyObject root)
    {
        if (root is ItemsControl itemsControl && _navGenerators.Add(itemsControl.ItemContainerGenerator))
        {
            itemsControl.ItemContainerGenerator.StatusChanged += OnNavigationContainersStatusChanged;
        }

        if (root is Button button
            && button.DataContext is NavigationItem { Key.Length: > 0 } item)
        {
            var expectedId = $"NavItem_{item.Key}";
            if (!string.Equals(AutomationProperties.GetAutomationId(button), expectedId, StringComparison.Ordinal))
            {
                AutomationProperties.SetAutomationId(button, expectedId);
            }
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            ApplyNavigationAutomationIdsRecursive(VisualTreeHelper.GetChild(root, index));
        }
    }

    private void DetachNavigationAutomationIds()
    {
        foreach (var generator in _navGenerators)
        {
            generator.StatusChanged -= OnNavigationContainersStatusChanged;
        }

        _navGenerators.Clear();
    }

    private static ItemsControl? FindSectionsItemsControl(DependencyObject root)
    {
        if (root is ItemsControl { Name: "SectionsItems" } itemsControl)
        {
            return itemsControl;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            if (FindSectionsItemsControl(VisualTreeHelper.GetChild(root, index)) is { } match)
            {
                return match;
            }
        }

        return null;
    }
}

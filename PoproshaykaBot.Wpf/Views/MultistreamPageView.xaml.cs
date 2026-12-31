using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KeepShell.Bootstrap;
using KeepShell.Views;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;

namespace PoproshaykaBot.Wpf.Views;

public partial class MultistreamPageView : UserControl, IView<MultistreamPageViewModel>
{
    public static readonly DependencyProperty TopStripCardMinWidthProperty = DependencyProperty.Register(
        nameof(TopStripCardMinWidth),
        typeof(double),
        typeof(MultistreamPageView),
        new PropertyMetadata(BaseCardMinWidth));

    public static readonly DependencyProperty IsAutomationButtonWrappedProperty = DependencyProperty.Register(
        nameof(IsAutomationButtonWrapped),
        typeof(bool),
        typeof(MultistreamPageView),
        new PropertyMetadata(false));

    private const double BaseCardMinWidth = 224;
    private const double BaseAutomationButtonWidth = 196;
    private const double TopStripSpacing = 8;
    private const double WrapHysteresis = 24;

    private MultistreamPageViewModel? _page;
    private bool _revealingSection;

    public MultistreamPageView()
    {
        InitializeComponent();
        PlatformStepTabsList.SelectionChanged += (_, _) => DetailScroll.ScrollToTop();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => UpdateTopStripLayout();
        AutomationNavigationButton.SizeChanged += (_, _) => UpdateTopStripLayout();
        DataContextChanged += (_, e) =>
        {
            if (IsLoaded)
            {
                AttachPage(e.NewValue as MultistreamPageViewModel);
                UpdateTopStripLayout();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                RevealableInputs.MaskAll(this);
                DetailScroll.ScrollToTop();
            }

            if (_page is { } page)
            {
                page.Status.SetPageOnScreen(IsVisible);
                if (IsVisible)
                {
                    RevealSection(page);
                }
            }
        };
    }

    public double TopStripCardMinWidth
    {
        get => (double)GetValue(TopStripCardMinWidthProperty);
        set => SetValue(TopStripCardMinWidthProperty, value);
    }

    public bool IsAutomationButtonWrapped
    {
        get => (bool)GetValue(IsAutomationButtonWrappedProperty);
        set => SetValue(IsAutomationButtonWrappedProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        FontScaleManager.Changed -= OnFontScaleChanged;
        FontScaleManager.Changed += OnFontScaleChanged;
        AttachPage(DataContext as MultistreamPageViewModel);
        UpdateTopStripLayout();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        FontScaleManager.Changed -= OnFontScaleChanged;
        AttachPage(null);
    }

    private void OnFontScaleChanged(object? sender, double e)
    {
        UpdateTopStripLayout();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (IsLoaded)
            {
                UpdateTopStripLayout();
            }
        });
    }

    internal void UpdateTopStripLayout()
    {
        var scale = Math.Max(1.0, FontScaleManager.Current);
        var minCardWidth = Math.Round(BaseCardMinWidth * scale);
        if (!TopStripCardMinWidth.Equals(minCardWidth))
        {
            TopStripCardMinWidth = minCardWidth;
        }

        var width = ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var cardCount = Math.Clamp(_page?.Cards.Count ?? 2, 1, 2);
        var automationWidth = AutomationNavigationButton.ActualWidth > 0
            ? AutomationNavigationButton.ActualWidth
            : AutomationNavigationButton.DesiredSize.Width > 0
                ? AutomationNavigationButton.DesiredSize.Width
                : Math.Round(BaseAutomationButtonWidth * scale);

        var minInlineWidth = cardCount * minCardWidth
            + Math.Max(0, cardCount - 1) * TopStripSpacing
            + TopStripSpacing
            + automationWidth;
        var nextWrapped = ResolveAutomationWrapped(IsAutomationButtonWrapped, width, minInlineWidth);
        if (nextWrapped != IsAutomationButtonWrapped)
        {
            IsAutomationButtonWrapped = nextWrapped;
        }
    }

    internal static bool ResolveAutomationWrapped(bool currentWrapped, double availableWidth, double minInlineWidth)
    {
        if (availableWidth <= 0)
        {
            return currentWrapped;
        }

        if (!currentWrapped && availableWidth < minInlineWidth)
        {
            return true;
        }

        if (currentWrapped && availableWidth >= minInlineWidth + WrapHysteresis)
        {
            return false;
        }

        return currentWrapped;
    }

    private void AttachPage(MultistreamPageViewModel? page)
    {
        if (ReferenceEquals(_page, page))
        {
            return;
        }

        if (_page is not null)
        {
            _page.SectionRequested -= OnSectionRequested;
            _page.PlatformStepChanged -= OnPlatformStepChanged;
            _page.Status.SetPageOnScreen(false);
        }

        _page = page;
        if (_page is not null)
        {
            _page.SectionRequested += OnSectionRequested;
            _page.PlatformStepChanged += OnPlatformStepChanged;
            _page.Status.SetPageOnScreen(IsVisible);
            RevealSection(_page);
        }
    }

    private void OnPlatformStepChanged(object? sender, EventArgs e)
    {
        DetailScroll.ScrollToTop();
        if (sender is MultistreamPageViewModel page)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (ReferenceEquals(_page, page) && IsVisible)
                {
                    DetailScroll.ScrollToTop();
                }
            });
        }
    }

    private void OnSectionRequested(object? sender, EventArgs e)
    {
        if (sender is MultistreamPageViewModel page)
        {
            RevealSection(page);
        }
    }

    private void RevealSection(MultistreamPageViewModel page)
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!ReferenceEquals(_page, page) || !IsVisible)
            {
                return;
            }

            ApplySectionReveal(page);
        });
    }

    internal void ApplySectionRevealForTest(MultistreamPageViewModel page) => ApplySectionReveal(page);

    private void ApplySectionReveal(MultistreamPageViewModel page)
    {
        var section = page.TakeSectionRequest();
        if (section == MultistreamSection.None)
        {
            return;
        }

        DetailScroll.UpdateLayout();
        var target = section switch
        {
            MultistreamSection.Automation => FindControl(AutomationSection, control => control.IsTabStop),
            MultistreamSection.Parameters => FindControl(PlatformSettingsHost, control =>
                    AutomationProperties.GetAutomationId(control) == "MultistreamEnableYouTube")
                ?? FindControl(PlatformSettingsHost, control => control.IsTabStop),
            MultistreamSection.Platforms => FindPlatformTarget(page.SelectedCard),
            MultistreamSection.Accounts => FindControl(PlatformAccountsHost, control => control.IsTabStop),
            MultistreamSection.BotAuthorization => FindControl(ChannelEditor, control =>
                    AutomationProperties.GetAutomationId(control) is "ChannelBotAuthorization" or "DefaultBotAuthorization")
                ?? FindChannelTarget(),
            _ => FindChannelTarget(),
        };

        _revealingSection = true;
        try
        {
            DetailScroll.ScrollToTop();
            target?.Focus();
        }
        finally
        {
            _revealingSection = false;
        }
    }

    private Control? FindPlatformTarget(MultistreamPlatformCard? card)
    {
        if (card is null)
        {
            return null;
        }

        return PlatformCards.ItemContainerGenerator.ContainerFromItem(card) as Control;
    }

    private Control? FindChannelTarget() =>
        FindControl(ChannelEditor, control => AutomationProperties.GetAutomationId(control) == "ChannelCatalogSelection")
        ?? FindControl(ChannelEditor, control => control.IsTabStop);

    private static Control? FindControl(DependencyObject root, Predicate<Control> matches)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Control { Focusable: true, IsVisible: true, IsEnabled: true } control && matches(control))
            {
                return control;
            }

            if (FindControl(child, matches) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private void SuppressNavigationAutoScroll(object sender, RequestBringIntoViewEventArgs e)
    {
        if (_revealingSection)
        {
            e.Handled = true;
        }
    }
}

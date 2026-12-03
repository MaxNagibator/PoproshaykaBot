using KeepShell.Bootstrap;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PoproshaykaBot.Wpf.Bootstrap;
using System.Windows;
using System.Windows.Media;
using DrawingColor = System.Drawing.Color;

namespace PoproshaykaBot.Wpf.Infrastructure;

public sealed class WebViewThemeBackground
{
    private readonly bool _syncPreferredColorScheme;
    private WebView2? _webView;

    private WebViewThemeBackground(WebView2 webView, bool syncPreferredColorScheme)
    {
        _webView = webView;
        _syncPreferredColorScheme = syncPreferredColorScheme;
        webView.Loaded += OnLoaded;
        ThemeManager.Changed += OnThemeChanged;
        Apply();
    }

    public static WebViewThemeBackground Attach(WebView2 webView, bool syncPreferredColorScheme = false)
    {
        ArgumentNullException.ThrowIfNull(webView);

        return new(webView, syncPreferredColorScheme);
    }

    public void ApplyPreferredColorScheme()
    {
        if (_webView?.CoreWebView2 is { } core)
        {
            core.Profile.PreferredColorScheme = ResolvePreferredColorScheme(ThemeManager.Current);
        }
    }

    internal static CoreWebView2PreferredColorScheme ResolvePreferredColorScheme(ThemeDefinition? theme) =>
        theme?.IsDark switch
        {
            true => CoreWebView2PreferredColorScheme.Dark,
            false => CoreWebView2PreferredColorScheme.Light,
            null => CoreWebView2PreferredColorScheme.Auto,
        };

    public void Detach()
    {
        if (_webView is null)
        {
            return;
        }

        _webView.Loaded -= OnLoaded;
        ThemeManager.Changed -= OnThemeChanged;
        _webView = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Apply();
    }

    private void OnThemeChanged(object? sender, ThemeDefinition theme)
    {
        Apply();
        if (_syncPreferredColorScheme && _webView?.CoreWebView2 is { } core)
        {
            core.Profile.PreferredColorScheme = ResolvePreferredColorScheme(theme);
        }
    }

    private void Apply()
    {
        if (_webView?.TryFindResource(ThemeKeys.BgSurface) is not SolidColorBrush brush)
        {
            return;
        }

        var color = brush.Color;
        _webView.DefaultBackgroundColor = DrawingColor.FromArgb(color.A, color.R, color.G, color.B);
    }
}

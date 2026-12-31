using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Wpf;
using PoproshaykaBot.Wpf.Infrastructure;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PoproshaykaBot.Wpf.Views.Dialogs;

public class EmbeddedBrowserWindow : Window
{
    private const int MonitorDefaultToNearest = 2;
    private WebViewThemeBackground? _theme;

    protected EmbeddedBrowserWindow()
    {
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowChromeTheming.Attach(this);
    }

    protected void AttachBrowser(WebView2 browser) =>
        _theme = WebViewThemeBackground.Attach(browser, syncPreferredColorScheme: true);

    protected void DetachBrowser() => _theme?.Detach();

    protected async Task InitializeBrowserAsync(WebView2 browser, string folder, string? profileName, ILogger logger, CancellationToken lifetime)
    {
        var environment = await WebView2EnvironmentFactory.CreateAsync(folder, logger, lifetime);
        lifetime.ThrowIfCancellationRequested();
        if (profileName is null)
        {
            await browser.EnsureCoreWebView2Async(environment);
        }
        else
        {
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profileName;
            await browser.EnsureCoreWebView2Async(environment, options);
        }
        lifetime.ThrowIfCancellationRequested();
        _theme?.ApplyPreferredColorScheme();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyOwnerMonitorBounds();
    }

    private void ApplyOwnerMonitorBounds()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source)
        {
            return;
        }

        var anchor = Owner is null ? IntPtr.Zero : new WindowInteropHelper(Owner).Handle;
        var monitor = MonitorFromWindow(anchor == IntPtr.Zero ? source.Handle : anchor, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };

        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        var transform = source.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var work = transform.Transform(new Vector(info.WorkRight - info.WorkLeft, info.WorkBottom - info.WorkTop));

        if (work.X > 0)
        {
            var maxWidth = Math.Floor(work.X);
            SetCurrentValue(MaxWidthProperty, maxWidth);
            SetCurrentValue(MinWidthProperty, Math.Min(MinWidth, maxWidth));
        }

        if (work.Y > 0)
        {
            var maxHeight = Math.Floor(work.Y);
            SetCurrentValue(MaxHeightProperty, maxHeight);
            SetCurrentValue(MinHeightProperty, Math.Min(MinHeight, maxHeight));
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public int MonitorLeft;
        public int MonitorTop;
        public int MonitorRight;
        public int MonitorBottom;
        public int WorkLeft;
        public int WorkTop;
        public int WorkRight;
        public int WorkBottom;
        public int Flags;
    }
}

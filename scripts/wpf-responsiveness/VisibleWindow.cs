using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PoproshaykaBot.Responsiveness;

internal sealed class VisibleWindow : IDisposable
{
    private const int UserObjectReceivesInput = 6;
    private const int ExtendedFrameBounds = 9;
    private const int Cloaked = 14;
    private const uint PreviousWindow = 3;
    private const uint DefaultToPrimaryMonitor = 1;
    private const uint KeepSize = 1;
    private const uint DoNotActivate = 0x10;

    private readonly HwndSource _source;
    private readonly nint _handle;
    private readonly nint _desktop;
    private readonly uint _presentFailure;
    private readonly RectI _workArea;
    private readonly string _monitorName;
    private System.Threading.Timer? _timer;
    private string? _failure;
    private int _measuring;

    public VisibleWindow(Window window, double maximumWidth, double height, string? monitorName)
    {
        _desktop = GetThreadDesktop(GetCurrentThreadId());
        RequireInputDesktop();

        _source = (HwndSource)PresentationSource.FromVisual(window)!;
        _handle = _source.Handle;
        _presentFailure = RegisterWindowMessage("NeedsRePresentOnWake");
        if (_presentFailure == 0)
            throw new InvalidOperationException("Не удалось подписаться на сбои показа кадров WPF.");

        var (monitor, info) = FindMonitor(monitorName);
        _workArea = info.Work;
        _monitorName = info.Device;
        if (MonitorFromWindow(_handle, 0) != monitor)
            PlaceAt(_workArea.Left, _workArea.Top);

        var dpi = GetDpiForWindow(_handle);
        if (dpi == 0 || MonitorFromWindow(_handle, 0) != monitor)
            throw new InvalidOperationException($"Не удалось определить масштаб окна на мониторе {_monitorName}.");
        int widthPixels = (int)Math.Ceiling(maximumWidth * dpi / 96.0);
        int heightPixels = (int)Math.Ceiling(height * dpi / 96.0);
        if (widthPixels > _workArea.Width || heightPixels > _workArea.Height)
            throw new InvalidOperationException($"На мониторе {_monitorName} не хватает места для окна {maximumWidth}×{height} DIP. Освободите рабочую область или уменьшите масштаб Windows.");

        PlaceAt(_workArea.Left + (_workArea.Width - widthPixels) / 2,
            _workArea.Top + (_workArea.Height - heightPixels) / 2);
        _source.AddHook(OnWindowMessage);
        ComponentDispatcher.ThreadFilterMessage += OnThreadMessage;
        window.Activate();
    }

    public object WorkArea => new
    {
        Device = _monitorName, LeftPx = _workArea.Left, TopPx = _workArea.Top,
        WidthPx = _workArea.Width, HeightPx = _workArea.Height,
    };
    public RenderMode? RenderMode => _source.CompositionTarget?.RenderMode;

    private void PlaceAt(int left, int top)
    {
        if (!SetWindowPos(_handle, 0, left, top, 0, 0, KeepSize | DoNotActivate))
            throw new InvalidOperationException($"Не удалось вывести окно измерения на монитор {_monitorName}.");
    }

    private static (nint Handle, MonitorInfo Info) FindMonitor(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            var primary = MonitorFromPoint(default, DefaultToPrimaryMonitor);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(primary, ref info))
                throw new InvalidOperationException("Не удалось определить рабочую область основного монитора.");
            return (primary, info);
        }

        (nint Handle, MonitorInfo Info) selected = default;
        var enumerated = EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info) && string.Equals(info.Device, name, StringComparison.OrdinalIgnoreCase))
                selected = (monitor, info);
            return true;
        }, 0);
        if (!enumerated || selected.Handle == 0)
            throw new InvalidOperationException($"Windows не предоставила монитор {name}. Проверьте номер подключённого дисплея.");
        return selected;
    }

    public void Start()
    {
        Volatile.Write(ref _measuring, 1);
        Check();
        _timer = new System.Threading.Timer(_ =>
        {
            var failure = VisibilityFailure();
            if (failure is not null) Interlocked.CompareExchange(ref _failure, failure, null);
        }, null, 25, 25);
    }

    public void Check()
    {
        var failure = Volatile.Read(ref _failure) ?? VisibilityFailure();
        if (failure is not null) throw new InvalidOperationException(failure);
    }

    private void RequireInputDesktop()
    {
        if (!ReceivesInput())
            throw new InvalidOperationException("Окно запущено на скрытом рабочем столе. Выполните команду в обычном PowerShell на рабочем столе Windows, который сейчас принимает ввод.");
    }

    private bool ReceivesInput() => _desktop != 0 &&
        GetUserObjectInformation(_desktop, UserObjectReceivesInput, out int receivesInput, sizeof(int), out _) &&
        receivesInput != 0;

    private string? VisibilityFailure()
    {
        if (!ReceivesInput())
            return "Windows переключила рабочий стол. Повторите замер на рабочем столе, который принимает ввод.";
        if (!IsWindowVisible(_handle) || IsIconic(_handle) || !VisibleFrame(_handle, out var window))
            return "Окно приложения скрыто или свёрнуто. Повторите замер с видимым окном.";
        if (!_workArea.Contains(window))
            return "Окно приложения вышло за рабочую область монитора. Повторите замер и оставьте окно на месте.";

        for (var above = GetWindow(_handle, PreviousWindow); above != 0; above = GetWindow(above, PreviousWindow))
        {
            if (IsWindowVisible(above) && !IsIconic(above) &&
                VisibleFrame(above, out var covering, allowWin32Bounds: true) && covering.Intersects(window))
                return "Другое окно перекрыло окно приложения. Повторите замер и оставьте его открытым поверх остальных окон.";
        }

        return null;
    }

    private static bool VisibleFrame(nint handle, out RectI rect, bool allowWin32Bounds = false)
    {
        rect = default;
        var known = DwmGetWindowAttribute(handle, Cloaked, out int cloaked, sizeof(int)) == 0;
        if (known && cloaked != 0) return false;
        var frameKnown = DwmGetWindowAttribute(handle, ExtendedFrameBounds, out rect, Marshal.SizeOf<RectI>()) == 0;
        return (known && frameKnown || allowWin32Bounds && (frameKnown || GetWindowRect(handle, out rect))) &&
            rect.Width > 0 && rect.Height > 0;
    }

    private nint OnWindowMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        ObserveMessage(message, wParam);
        return 0;
    }

    private void OnThreadMessage(ref MSG message, ref bool handled)
    {
        if (message.hwnd == _handle) ObserveMessage(message.message, message.wParam);
    }

    private void ObserveMessage(int message, nint wParam)
    {
        // WPF sends this message after Direct3D reports S_PRESENT_OCCLUDED.
        const int size = 0x0005;
        const int showWindow = 0x0018;
        if (Volatile.Read(ref _measuring) != 0)
        {
            string? failure = (uint)message == _presentFailure
                ? "Direct3D сообщил, что окно недоступно для показа (S_PRESENT_OCCLUDED). Замер остановлен. Повторите его, оставив окно полностью видимым."
                : message == size && wParam == 1 || message == showWindow && wParam == 0
                    ? "Окно приложения скрыто или свёрнуто. Повторите замер с видимым окном."
                    : null;
            if (failure is not null) Interlocked.CompareExchange(ref _failure, failure, null);
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref _measuring, 0);
        _timer?.Dispose();
        ComponentDispatcher.ThreadFilterMessage -= OnThreadMessage;
        if (!_source.IsDisposed) _source.RemoveHook(OnWindowMessage);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectI
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly bool Contains(RectI other) =>
            Left <= other.Left && Top <= other.Top && Right >= other.Right && Bottom >= other.Bottom;
        public readonly bool Intersects(RectI other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointI { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public RectI Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool MonitorCallback(nint monitor, nint context, nint bounds, nint data);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, out int value, int length, out int needed);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(PointI point, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint handle, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint context, nint clip, MonitorCallback callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint handle, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint handle, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out RectI rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out int output, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out RectI output, int size);
}

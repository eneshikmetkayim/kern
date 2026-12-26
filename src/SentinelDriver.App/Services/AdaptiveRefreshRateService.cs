using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.Services;

/// <summary>
/// Event-driven Adaptive High-Refresh-Rate WPF rendering controller.
/// Overrides WPF's default 60Hz Timeline.DesiredFrameRate dynamically based on the physical monitor
/// hosting MainWindow, DirectX render tier, Windows animation setting, power state, and user preference.
/// Zero background timers and zero CompositionTarget.Rendering loops (0.000% idle CPU).
/// </summary>
public sealed class AdaptiveRefreshRateService : IDisposable
{
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int WM_DPICHANGED = 0x02E0;

    private static int _metadataRegistered;
    private static volatile int _currentTargetFps = 60;

    private Window? _window;
    private HwndSource? _hwndSource;
    private IntPtr _lastMonitorHandle = IntPtr.Zero;
    private AdaptiveFrameRateMode _mode = AdaptiveFrameRateMode.Adaptive;
    private AdaptiveFrameRateDecision _currentDecision = AdaptiveFrameRatePolicy.Evaluate(60, 2, true, false, false);

    public event Action<AdaptiveFrameRateDecision>? DecisionChanged;

    public AdaptiveFrameRateDecision CurrentDecision => _currentDecision;
    public static int CurrentTargetFps => _currentTargetFps;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    /// <summary>
    /// Registers the Timeline.DesiredFrameRate coercion callback ONCE during App.OnStartup.
    /// </summary>
    public static void RegisterGlobalTimelineCoercion()
    {
        if (Interlocked.Exchange(ref _metadataRegistered, 1) != 0)
            return;

        try
        {
            Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(Timeline),
                new FrameworkPropertyMetadata(null, null, CoerceDesiredFrameRate));
        }
        catch { }
    }

    private static object CoerceDesiredFrameRate(DependencyObject d, object baseValue)
    {
        // Respect explicit caller frame rate if set; otherwise supply our live adaptive monitor target
        if (baseValue is int explicitFps && explicitFps > 0)
            return Math.Min(explicitFps, _currentTargetFps);

        return _currentTargetFps;
    }

    public void AttachToWindow(Window window, string initialModeKey)
    {
        _window = window;
        _mode = AdaptiveFrameRatePolicy.ParseMode(initialModeKey);

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            AttachHwndHook();
            RefreshNow(forceMonitorQuery: true);
        }

        if (window.IsLoaded)
        {
            AttachHwndHook();
            RefreshNow(forceMonitorQuery: true);
        }
        else
        {
            window.Loaded += OnLoaded;
        }
    }

    public void SetMode(string modeKey)
    {
        _mode = AdaptiveFrameRatePolicy.ParseMode(modeKey);
        RefreshNow(forceMonitorQuery: true);
    }

    public AdaptiveFrameRateDecision RefreshNow(bool forceMonitorQuery = false)
    {
        int monitorHz = QueryWindowMonitorHz(forceMonitorQuery);
        int renderTier = RenderCapability.Tier >> 16;
        bool animEnabled = SystemParameters.ClientAreaAnimation;
        var (onBattery, batterySaver, _) = DynamicSystemProfiler.QueryPowerState();

        var decision = AdaptiveFrameRatePolicy.Evaluate(
            monitorHz,
            renderTier,
            animEnabled,
            onBattery,
            batterySaver,
            _mode);

        _currentTargetFps = decision.TargetFps;
        bool changed = _currentDecision != decision;
        _currentDecision = decision;

        if (changed)
            DecisionChanged?.Invoke(decision);

        return decision;
    }

    private void AttachHwndHook()
    {
        if (_window == null || _hwndSource != null) return;
        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGED)
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && hMon != _lastMonitorHandle)
            {
                _lastMonitorHandle = hMon;
                RefreshNow(forceMonitorQuery: true);
            }
        }
        else if (msg is WM_DISPLAYCHANGE or WM_DPICHANGED or WM_POWERBROADCAST)
        {
            RefreshNow(forceMonitorQuery: true);
        }

        return IntPtr.Zero;
    }

    private int QueryWindowMonitorHz(bool forceMonitorQuery)
    {
        try
        {
            IntPtr hwnd = _window != null ? new WindowInteropHelper(_window).Handle : IntPtr.Zero;
            IntPtr hMon = hwnd != IntPtr.Zero ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
            if (hMon != IntPtr.Zero)
                _lastMonitorHandle = hMon;

            string? deviceName = null;
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
                    deviceName = mi.szDevice;
            }

            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency >= 30)
                return (int)dm.dmDisplayFrequency;

            // Primary display fallback
            dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency >= 30)
                return (int)dm.dmDisplayFrequency;
        }
        catch { }

        return AdaptiveFrameRatePolicy.MinFps;
    }

    public void Dispose()
    {
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }
        _window = null;
    }
}

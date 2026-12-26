using System.Runtime.InteropServices;
using System.Windows;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using WinDrawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace SentinelDriver.App.Services;

public sealed class TrayService : ITrayBalloonFallback, IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotificationDeliveryService _deliveryService;
    private WinForms.NotifyIcon? _notifyIcon;
    private WinForms.ContextMenuStrip? _menu;
    private WinDrawing.Icon? _icon;
    private Action? _onOpen;
    private Action<string>? _onActivated;
    private bool _disposed;

    public TrayService(NotificationDeliveryService? deliveryService = null)
    {
        _deliveryService = deliveryService ?? new NotificationDeliveryService();
    }

    public bool IsInitialized => _notifyIcon != null;

    /// <summary>
    /// Registers the window restore/activation callback used by both WinRT Toast clicks
    /// (body tap or "Open" action button) and fallback tray balloon clicks, even when
    /// MinimizeToTray is currently disabled.
    /// </summary>
    public void SetActivationHandler(Action onOpen, Action<string>? onActivated = null)
    {
        _onOpen = onOpen;
        _onActivated = onActivated ?? (_ => onOpen());
    }

    public void Initialize(Action onOpen, Action onCheckNow, Action onExit)
    {
        if (_disposed) return;

        _onOpen = onOpen;
        _onActivated ??= _ => onOpen();

        if (_notifyIcon != null)
            return;

        var loc = LocalizationService.Instance;
        _icon = LoadBrandIcon();
        _menu = new WinForms.ContextMenuStrip();
        _menu.Items.Add(loc["Tray.Open"], null, (_, _) => InvokeRestore("action=open&source=tray-menu"));
        _menu.Items.Add(loc["Tray.CheckNow"], null, (_, _) => onCheckNow());
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(loc["Tray.Exit"], null, (_, _) => onExit());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = $"{AppBrand.DisplayName} — {AppBrand.Tagline}",
            Visible = true,
            ContextMenuStrip = _menu
        };

        _notifyIcon.DoubleClick += (_, _) => InvokeRestore("action=open&source=tray-doubleclick");
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                InvokeRestore("action=open&source=tray-click");
        };
        _notifyIcon.BalloonTipClicked += (_, _) => InvokeRestore("action=open&source=balloon");
    }

    /// <summary>
    /// Routes Toast activation events (both body tap with empty/launch args and explicit "action=open" button clicks)
    /// to the registered restore callback safely.
    /// </summary>
    public void HandleToastActivation(string? arguments)
    {
        if (_disposed) return;
        InvokeRestore(arguments ?? string.Empty);
    }

    private void InvokeRestore(string arguments)
    {
        try
        {
            if (_onActivated != null)
                _onActivated(arguments);
            else
                _onOpen?.Invoke();
        }
        catch { }
    }

    /// <summary>
    /// Policy-aware notification dispatch using native Windows 10/11 WinRT Toast XML as the primary
    /// channel and NotifyIcon.ShowBalloonTip strictly as an explicit fallback when Toast delivery fails.
    /// </summary>
    public NotificationDispatchResult ShowPolicyAwareNotification(
        string title,
        string message,
        NotificationCategory category,
        NotificationSeverity severity,
        NotificationPreferences prefs,
        bool dryRunSuppressOsPopup = false)
    {
        return _deliveryService.Dispatch(
            title,
            message,
            category,
            severity,
            prefs,
            balloonFallback: _disposed ? null : this,
            dryRunSuppressOsPopup: dryRunSuppressOsPopup,
            onActivated: HandleToastActivation);
    }

    /// <summary>
    /// Explicit fallback implementation invoked ONLY by NotificationDeliveryService when WinRT Toast fails.
    /// Propagates errors so total delivery failures are accurately reported as Failed.
    /// </summary>
    public void ShowBalloon(string title, string message, NotificationSeverity severity)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(TrayService));

        if (_notifyIcon == null)
        {
            _icon ??= LoadBrandIcon();
            _notifyIcon = new WinForms.NotifyIcon
            {
                Icon = _icon,
                Text = AppBrand.DisplayName,
                Visible = true
            };
            _notifyIcon.DoubleClick += (_, _) => InvokeRestore("action=open&source=tray-doubleclick");
            _notifyIcon.BalloonTipClicked += (_, _) => InvokeRestore("action=open&source=balloon");
        }

        var tipIcon = severity == NotificationSeverity.Critical
            ? WinForms.ToolTipIcon.Warning
            : WinForms.ToolTipIcon.Info;
        _notifyIcon.ShowBalloonTip(5000, title, message, tipIcon);
    }

    public void ShowNotification(string title, string message, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Info)
    {
        if (_disposed) return;

        var severity = icon == WinForms.ToolTipIcon.Warning || icon == WinForms.ToolTipIcon.Error
            ? NotificationSeverity.Important
            : NotificationSeverity.Info;
        var prefs = new AppSettingsService().Load().Notifications.Normalize();
        ShowPolicyAwareNotification(title, message, NotificationCategory.DriverUpdates, severity, prefs);
    }

    public void ReleaseTrayIcon()
    {
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _menu?.Dispose();
        _menu = null;
        _icon?.Dispose();
        _icon = null;
    }

    private static WinDrawing.Icon LoadBrandIcon()
    {
        // Primary: load embedded multi-size KERN geometric K icon from WPF resources
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/kern.ico", UriKind.Absolute));
            if (streamInfo != null)
            {
                using var s = streamInfo.Stream;
                return new WinDrawing.Icon(s, new WinDrawing.Size(32, 32));
            }
        }
        catch { }

        // Fallback: draw crisp geometric K mark in GDI+ (never generic shield!)
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            using var bmp = new WinDrawing.Bitmap(32, 32);
            using (var g = WinDrawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = WinDrawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(WinDrawing.Color.FromArgb(0x1C, 0x1D, 0x21));
                using var white = new WinDrawing.SolidBrush(WinDrawing.Color.White);
                using var mint = new WinDrawing.SolidBrush(WinDrawing.Color.FromArgb(0x13, 0xD9, 0xA5));
                using var silver = new WinDrawing.SolidBrush(WinDrawing.Color.FromArgb(0xD9, 0xDC, 0xE1));
                g.FillPolygon(white, new[] { new WinDrawing.PointF(6, 4), new WinDrawing.PointF(12, 4), new WinDrawing.PointF(12, 28), new WinDrawing.PointF(6, 28) });
                g.FillPolygon(mint, new[] { new WinDrawing.PointF(13.5f, 14.5f), new WinDrawing.PointF(21, 4), new WinDrawing.PointF(27.5f, 4), new WinDrawing.PointF(19, 16) });
                g.FillPolygon(silver, new[] { new WinDrawing.PointF(18, 17), new WinDrawing.PointF(27.5f, 28), new WinDrawing.PointF(20.5f, 28), new WinDrawing.PointF(13.5f, 19.5f) });
            }

            hIcon = bmp.GetHicon();
            using var temp = WinDrawing.Icon.FromHandle(hIcon);
            return (WinDrawing.Icon)temp.Clone();
        }
        catch
        {
            return (WinDrawing.Icon)WinDrawing.SystemIcons.Application.Clone();
        }
        finally
        {
            if (hIcon != IntPtr.Zero)
                DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseTrayIcon();
    }
}

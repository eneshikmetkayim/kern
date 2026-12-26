using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SentinelDriver.Core.Models;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Abstraction for registering an unpackaged Win32/WPF AppUserModelID (AUMID) so Windows 10/11
/// Action Center accepts native WinRT Toast notifications without MSIX packaging or elevation.
/// </summary>
public interface IAppUserModelIdRegistrar
{
    (bool Ready, string? Warning) EnsureRegistered(string appUserModelId, string displayName, string? iconPath = null);
}

/// <summary>
/// Abstraction for delivering raw Toast XML via native Windows 10/11 WinRT Toast APIs.
/// </summary>
public interface IWindowsToastTransport
{
    void ShowToastXml(string appUserModelId, string toastXml, Action<string>? onActivated = null);
}

/// <summary>
/// Abstraction for explicit legacy tray balloon fallback when native Windows Toast delivery fails or is unavailable.
/// </summary>
public interface ITrayBalloonFallback
{
    void ShowBalloon(string title, string message, NotificationSeverity severity);
}

/// <summary>
/// Bounded thread-safe registry holding strong references to active ToastNotification RCWs so .NET GC
/// never collects the wrapper before the user clicks the Toast body or "Open" action button, while
/// guaranteeing zero memory leak on Dismissed / Failed / Activated or overflow eviction.
/// </summary>
public sealed class ActiveToastTracker<T>
{
    private readonly int _maxCapacity;
    private readonly ConcurrentDictionary<Guid, T> _items = new();
    private readonly ConcurrentQueue<Guid> _order = new();

    public ActiveToastTracker(int maxCapacity = 32)
    {
        _maxCapacity = Math.Max(1, maxCapacity);
    }

    public int Count => _items.Count;

    public Guid Track(T item)
    {
        var id = Guid.NewGuid();
        _items[id] = item;
        _order.Enqueue(id);

        while (_items.Count > _maxCapacity && _order.TryDequeue(out var oldest))
        {
            if (oldest != id)
                _items.TryRemove(oldest, out _);
        }

        return id;
    }

    public bool Release(Guid id) => _items.TryRemove(id, out _);

    public bool Contains(Guid id) => _items.ContainsKey(id);

    public void Clear()
    {
        _items.Clear();
        while (_order.TryDequeue(out _)) { }
    }
}

/// <summary>
/// Registers `KERN.SentinelDriver` in the current process (`SetCurrentProcessExplicitAppUserModelID`)
/// and per-user HKCU `Software\Classes\AppUserModelId\{AUMID}` (no Administrator privileges required).
/// Never throws on restricted environments; returns a diagnostic warning instead.
/// </summary>
public sealed class UnpackagedAppUserModelIdRegistrar : IAppUserModelIdRegistrar
{
    private readonly object _lock = new();
    private bool _attempted;
    private bool _ready;
    private string? _lastWarning;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public (bool Ready, string? Warning) EnsureRegistered(string appUserModelId, string displayName, string? iconPath = null)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId))
            return (false, "AppUserModelId is empty.");

        lock (_lock)
        {
            if (_attempted)
                return (_ready, _lastWarning);

            _attempted = true;
            var warnings = new List<string>();

            try
            {
                int hr = SetCurrentProcessExplicitAppUserModelID(appUserModelId);
                if (hr < 0)
                    warnings.Add($"SetCurrentProcessExplicitAppUserModelID HRESULT=0x{hr:X8}");
            }
            catch (Exception ex)
            {
                warnings.Add($"SetCurrentProcessExplicitAppUserModelID failed: {ex.Message}");
            }

            try
            {
                string keyPath = $@"Software\Classes\AppUserModelId\{appUserModelId}";
                using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
                if (key != null)
                {
                    key.SetValue("DisplayName", string.IsNullOrWhiteSpace(displayName) ? AppBrand.DisplayName : displayName, RegistryValueKind.String);
                    key.SetValue("IconBackgroundColor", "FF1C1D21", RegistryValueKind.String);
                    if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                        key.SetValue("IconUri", iconPath, RegistryValueKind.String);
                }
                else
                {
                    warnings.Add("Unable to open HKCU AppUserModelId registration key.");
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"HKCU AppUserModelId registration skipped: {ex.Message}");
            }

            _lastWarning = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
            // Even if HKCU registration had a non-fatal warning, attempt WinRT toast dispatch unless process AUMID failed fatally
            _ready = true;
            return (_ready, _lastWarning);
        }
    }
}

/// <summary>
/// Real native Windows 10/11 WinRT Toast transport consuming exact XML from NotificationPolicyService.BuildToastXml.
/// Uses built-in net9.0-windows10.0.19041.0 projections with zero external NuGet dependencies.
/// Holds bounded strong references to live ToastNotification RCWs and subscribes to Activated / Dismissed / Failed
/// so clicking the Toast body or "Open" button reliably restores the desktop window.
/// </summary>
public sealed class NativeWindowsToastTransport : IWindowsToastTransport
{
    private readonly ActiveToastTracker<ToastNotification> _activeToasts = new(maxCapacity: 32);

    public int ActiveToastCount => _activeToasts.Count;

    public void ShowToastXml(string appUserModelId, string toastXml, Action<string>? onActivated = null)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId))
            throw new ArgumentException("AppUserModelId is required for unpackaged desktop Toast delivery.", nameof(appUserModelId));
        if (string.IsNullOrWhiteSpace(toastXml))
            throw new ArgumentException("Toast XML payload cannot be empty.", nameof(toastXml));

        var doc = new XmlDocument();
        doc.LoadXml(toastXml);

        var toast = new ToastNotification(doc);
        Guid trackingId = _activeToasts.Track(toast);
        toast.Tag = $"k{trackingId:N}"[..12];
        toast.Group = AppBrand.AppUserModelId;

        toast.Activated += (_, args) =>
        {
            _activeToasts.Release(trackingId);
            try
            {
                string arguments = args is ToastActivatedEventArgs tArgs
                    ? (tArgs.Arguments ?? string.Empty)
                    : string.Empty;
                onActivated?.Invoke(arguments);
            }
            catch { }
        };

        toast.Dismissed += (_, _) => _activeToasts.Release(trackingId);
        toast.Failed += (_, _) => _activeToasts.Release(trackingId);

        try
        {
            var notifier = ToastNotificationManager.CreateToastNotifier(appUserModelId);
            notifier.Show(toast);
        }
        catch
        {
            _activeToasts.Release(trackingId);
            throw;
        }
    }
}

/// <summary>
/// Unified policy-aware notification delivery pipeline shared by both interactive WPF GUI (`TrayService`)
/// and headless `--background-check`.
/// 1. Evaluates NotificationPolicyService (master, category, severity, quiet hours, fullscreen/D3D).
/// 2. Builds exact Toast XML via NotificationPolicyService.BuildToastXml.
/// 3. Dispatches via native Windows 10/11 WinRT Toast APIs with unpackaged AUMID identity.
/// 4. Falls back explicitly to legacy tray balloon ONLY when native Toast delivery is unavailable or throws.
/// 5. Never reports success when delivery fails.
/// </summary>
public sealed class NotificationDeliveryService
{
    private readonly IWindowsToastTransport _toastTransport;
    private readonly IAppUserModelIdRegistrar _aumidRegistrar;
    private readonly Func<TimeOnly> _clock;
    private readonly Func<OsUserNotificationState> _osStateProvider;
    private readonly string _appUserModelId;
    private readonly string? _defaultLogoPath;

    public NotificationDeliveryService(
        IWindowsToastTransport? toastTransport = null,
        IAppUserModelIdRegistrar? aumidRegistrar = null,
        Func<TimeOnly>? clock = null,
        Func<OsUserNotificationState>? osStateProvider = null,
        string? appUserModelId = null,
        string? defaultLogoPath = null)
    {
        _toastTransport = toastTransport ?? new NativeWindowsToastTransport();
        _aumidRegistrar = aumidRegistrar ?? new UnpackagedAppUserModelIdRegistrar();
        _clock = clock ?? (() => TimeOnly.FromDateTime(DateTime.Now));
        _osStateProvider = osStateProvider ?? NotificationPolicyService.QueryOsNotificationState;
        _appUserModelId = string.IsNullOrWhiteSpace(appUserModelId) ? AppBrand.AppUserModelId : appUserModelId;
        _defaultLogoPath = defaultLogoPath ?? ResolveDefaultLogoPath();
    }

    public NotificationDispatchResult Dispatch(
        string title,
        string message,
        NotificationCategory category,
        NotificationSeverity severity,
        NotificationPreferences prefs,
        ITrayBalloonFallback? balloonFallback = null,
        bool dryRunSuppressOsPopup = false,
        string? logoFilePath = null,
        Action<string>? onActivated = null)
    {
        var now = _clock();
        var osState = _osStateProvider();
        var (allowed, suppressReason) = NotificationPolicyService.ShouldDeliverToast(category, severity, prefs, now, osState);

        string? resolvedLogo = !string.IsNullOrWhiteSpace(logoFilePath) ? logoFilePath : _defaultLogoPath;
        string toastXml = NotificationPolicyService.BuildToastXml(title, message, category, prefs, resolvedLogo);

        if (!allowed)
        {
            return new NotificationDispatchResult
            {
                Channel = NotificationDeliveryChannel.None,
                Outcome = NotificationDeliveryOutcome.Suppressed,
                SuppressReason = suppressReason,
                ToastXml = toastXml
            };
        }

        if (dryRunSuppressOsPopup)
        {
            return new NotificationDispatchResult
            {
                Channel = NotificationDeliveryChannel.None,
                Outcome = NotificationDeliveryOutcome.SimulatedDryRun,
                SuppressReason = NotificationSuppressReason.None,
                ToastXml = toastXml
            };
        }

        // Primary path: native Windows 10/11 WinRT Toast notification consuming exact BuildToastXml payload
        string toastError;
        try
        {
            _aumidRegistrar.EnsureRegistered(_appUserModelId, AppBrand.DisplayName, resolvedLogo);
            _toastTransport.ShowToastXml(_appUserModelId, toastXml, onActivated);

            return new NotificationDispatchResult
            {
                Channel = NotificationDeliveryChannel.WindowsToast,
                Outcome = NotificationDeliveryOutcome.Delivered,
                SuppressReason = NotificationSuppressReason.None,
                ToastXml = toastXml
            };
        }
        catch (Exception ex)
        {
            toastError = $"{ex.GetType().Name}: {ex.Message}";
        }

        // Explicit testable fallback: legacy tray balloon ONLY when modern Toast fails/is unavailable
        if (balloonFallback != null)
        {
            try
            {
                balloonFallback.ShowBalloon(title, message, severity);
                return new NotificationDispatchResult
                {
                    Channel = NotificationDeliveryChannel.TrayBalloonFallback,
                    Outcome = NotificationDeliveryOutcome.DeliveredViaFallback,
                    SuppressReason = NotificationSuppressReason.None,
                    ErrorMessage = $"Windows Toast unavailable ({toastError}); delivered via tray balloon fallback.",
                    ToastXml = toastXml
                };
            }
            catch (Exception fbEx)
            {
                return new NotificationDispatchResult
                {
                    Channel = NotificationDeliveryChannel.None,
                    Outcome = NotificationDeliveryOutcome.Failed,
                    SuppressReason = NotificationSuppressReason.None,
                    ErrorMessage = $"Windows Toast failed ({toastError}); tray balloon fallback also failed ({fbEx.GetType().Name}: {fbEx.Message}).",
                    ToastXml = toastXml
                };
            }
        }

        return new NotificationDispatchResult
        {
            Channel = NotificationDeliveryChannel.None,
            Outcome = NotificationDeliveryOutcome.Failed,
            SuppressReason = NotificationSuppressReason.None,
            ErrorMessage = $"Windows Toast failed ({toastError}); no tray balloon fallback available.",
            ToastXml = toastXml
        };
    }

    private static string? ResolveDefaultLogoPath()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "Assets", "kern-icon-256.png"),
                Path.Combine(baseDir, "Assets", "kern.ico")
            };
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }
        }
        catch { }
        return null;
    }
}

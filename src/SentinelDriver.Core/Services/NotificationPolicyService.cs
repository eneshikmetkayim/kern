using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Pure, unit-testable notification policy engine &amp; Windows 11 KERN-branded Toast XML generator.
/// Supports master toggle, 6 category toggles, severity filtering, overnight/same-day Quiet Hours,
/// fullscreen/D3D game auto-mute via SHQueryUserNotificationState, silent audio mode, and custom thresholds.
/// </summary>
public sealed class NotificationPolicyService
{
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    public static OsUserNotificationState QueryOsNotificationState()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0 && state >= 1 && state <= 7)
                return (OsUserNotificationState)state;
        }
        catch { }
        return OsUserNotificationState.AcceptsNotifications;
    }

    public static bool IsWithinQuietHours(TimeOnly nowLocal, string startHhMm, string endHhMm)
    {
        if (!TryParseTime(startHhMm, out var start) || !TryParseTime(endHhMm, out var end))
            return false;

        if (start == end)
            return false;

        // Same-day range (e.g., 13:00 -> 15:00)
        if (start < end)
            return nowLocal >= start && nowLocal < end;

        // Overnight wrap (e.g., 23:00 -> 08:00)
        return nowLocal >= start || nowLocal < end;
    }

    public static bool IsFullscreenOrBusyState(OsUserNotificationState osState) => osState is
        OsUserNotificationState.Busy or
        OsUserNotificationState.RunningD3dFullScreen or
        OsUserNotificationState.PresentationMode or
        OsUserNotificationState.QuietTime;

    public static bool PassesSeverityFilter(NotificationSeverity severity, AlertSeverityFilter filter) => filter switch
    {
        AlertSeverityFilter.CriticalOnly => severity == NotificationSeverity.Critical,
        AlertSeverityFilter.ImportantAndCritical => severity >= NotificationSeverity.Important,
        _ => true
    };

    public static (bool Allowed, NotificationSuppressReason Reason) ShouldDeliverToast(
        NotificationCategory category,
        NotificationSeverity severity,
        NotificationPreferences prefs,
        TimeOnly nowLocal,
        OsUserNotificationState osState)
    {
        var p = (prefs ?? new NotificationPreferences()).Normalize();

        if (!p.NotificationsEnabled)
            return (false, NotificationSuppressReason.MasterDisabled);

        if (!p.IsCategoryEnabled(category))
            return (false, NotificationSuppressReason.CategoryDisabled);

        if (!PassesSeverityFilter(severity, p.InAppAlertSeverity))
            return (false, NotificationSuppressReason.SeverityFiltered);

        if (p.QuietHoursEnabled && IsWithinQuietHours(nowLocal, p.QuietHoursStart, p.QuietHoursEnd))
            return (false, NotificationSuppressReason.QuietHours);

        if (p.SuppressInFullscreenOrGames && IsFullscreenOrBusyState(osState))
            return (false, NotificationSuppressReason.FullscreenOrGame);

        return (true, NotificationSuppressReason.None);
    }

    public static bool ShouldShowInAppAlert(
        NotificationCategory category,
        NotificationSeverity severity,
        NotificationPreferences prefs)
    {
        var p = (prefs ?? new NotificationPreferences()).Normalize();
        if (!p.IsCategoryEnabled(category))
            return false;
        return PassesSeverityFilter(severity, p.InAppAlertSeverity);
    }

    public static bool ShouldAlertDriverStoreCleanup(long reclaimableBytes, NotificationPreferences prefs)
    {
        var p = (prefs ?? new NotificationPreferences()).Normalize();
        if (!p.NotifyDriverStoreCleanup) return false;
        double reclaimableMb = reclaimableBytes / (1024.0 * 1024.0);
        return reclaimableMb >= p.DriverStoreCleanupWarningMb &&
               PassesSeverityFilter(NotificationSeverity.Important, p.InAppAlertSeverity);
    }

    public static string BuildToastXml(
        string title,
        string message,
        NotificationCategory category,
        NotificationPreferences prefs,
        string? logoFilePath = null)
    {
        var p = (prefs ?? new NotificationPreferences()).Normalize();
        string escTitle = SecurityElement.Escape(title ?? AppBrand.DisplayName) ?? AppBrand.DisplayName;
        string escMsg = SecurityElement.Escape(message ?? string.Empty) ?? string.Empty;
        string escAttr = SecurityElement.Escape($"{AppBrand.DisplayName} · {GetCategoryAttribution(category)}") ?? AppBrand.DisplayName;

        string logoTag = !string.IsNullOrWhiteSpace(logoFilePath) && File.Exists(logoFilePath)
            ? $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{SecurityElement.Escape(new Uri(logoFilePath).AbsoluteUri)}\" />"
            : string.Empty;

        string audioTag = p.SoundMode == NotificationSoundMode.Silent
            ? "<audio silent=\"true\" />"
            : "<audio src=\"ms-winsoundevent:Notification.Default\" />";

        string openActionText = LocalizationService.Instance.Format("Notif.OpenAppAction", AppBrand.DisplayName);
        if (string.Equals(openActionText, "Notif.OpenAppAction", StringComparison.Ordinal))
            openActionText = $"Open {AppBrand.DisplayName}";

        return $"""
            <toast launch="action=open&amp;category={category}">
              <visual>
                <binding template="ToastGeneric">
                  <text>{escTitle}</text>
                  <text>{escMsg}</text>
                  <text placement="attribution">{escAttr}</text>
                  {logoTag}
                </binding>
              </visual>
              <actions>
                <action content="{SecurityElement.Escape(openActionText)}" arguments="action=open" activationType="foreground" />
              </actions>
              {audioTag}
            </toast>
            """;
    }

    public static string GetCategoryAttribution(NotificationCategory category)
    {
        var loc = LocalizationService.Instance;
        return category switch
        {
            NotificationCategory.DriverUpdates => loc["Notif.CatUpdates"],
            NotificationCategory.InstallAndRollback => loc["Notif.CatInstall"],
            NotificationCategory.StorageAndBatteryHealth => loc["Notif.CatHealth"],
            NotificationCategory.MemoryPressure => loc["Notif.CatMemory"],
            NotificationCategory.DriverStoreCleanup => loc["Notif.CatCleanup"],
            NotificationCategory.ArchitectureAndBcd => loc["Notif.CatArch"],
            _ => AppBrand.DisplayName
        };
    }

    public static string FormatSuppressReason(NotificationSuppressReason reason)
    {
        var loc = LocalizationService.Instance;
        return reason switch
        {
            NotificationSuppressReason.MasterDisabled => loc["Notif.SuppressMaster"],
            NotificationSuppressReason.CategoryDisabled => loc["Notif.SuppressCategory"],
            NotificationSuppressReason.SeverityFiltered => loc["Notif.SuppressSeverity"],
            NotificationSuppressReason.QuietHours => loc["Notif.SuppressQuietHours"],
            NotificationSuppressReason.FullscreenOrGame => loc["Notif.SuppressFullscreen"],
            _ => loc["Notif.SuppressNone"]
        };
    }

    private static bool TryParseTime(string? text, out TimeOnly result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return TimeOnly.TryParseExact(text.Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    }
}

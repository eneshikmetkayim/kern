using System.Windows;
using SentinelDriver.App.Views;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.Services;

/// <summary>
/// Centralized KERN Fluent modal dialog service replacing ALL vanilla System.Windows.MessageBox.Show calls.
/// Respects active Dark/Light theme, 22-language i18n, and Arabic RTL flow direction.
/// </summary>
public static class KernDialogService
{
    public static bool ShowElevationRequired(
        string featureTitle,
        string reason,
        IReadOnlyList<string>? unlockedCapabilities = null)
    {
        var loc = LocalizationService.Instance;
        var caps = unlockedCapabilities ?? new[]
        {
            loc["Dialog.UacCap1"],
            loc["Dialog.UacCap2"],
            loc["Dialog.UacCap3"]
        };

        return ShowInternal(
            KernDialogKind.Elevation,
            string.IsNullOrWhiteSpace(featureTitle) ? loc["Dialog.UacTitle"] : featureTitle,
            reason,
            loc["Dialog.UacRelaunchBtn"],
            loc["Dialog.UacStayStandardBtn"],
            loc["Dialog.UacCapHeader"],
            caps);
    }

    public static bool ShowConfirm(
        string title,
        string message,
        string? confirmText = null,
        string? cancelText = null,
        IReadOnlyList<string>? bullets = null,
        string? bulletHeader = null)
    {
        var loc = LocalizationService.Instance;
        return ShowInternal(
            KernDialogKind.Confirm,
            title,
            message,
            confirmText ?? loc["Dialog.ConfirmBtn"],
            cancelText ?? loc["Dialog.CancelBtn"],
            bulletHeader,
            bullets);
    }

    public static bool ShowWarning(
        string title,
        string message,
        string? confirmText = null,
        string? cancelText = null,
        IReadOnlyList<string>? bullets = null,
        string? bulletHeader = null)
    {
        var loc = LocalizationService.Instance;
        return ShowInternal(
            KernDialogKind.Warning,
            title,
            message,
            confirmText ?? loc["Dialog.ContinueBtn"],
            cancelText ?? loc["Dialog.CancelBtn"],
            bulletHeader,
            bullets);
    }

    public static bool ShowRestoreConfirmation(
        string snapshotLabel,
        int driverCount,
        bool isElevated)
    {
        var loc = LocalizationService.Instance;
        var bullets = new List<string>
        {
            loc["Dialog.RestoreImpactPnp"],
            isElevated ? loc["Dialog.RestoreImpactAdminReady"] : loc["Dialog.RestoreImpactAdminRequired"],
            loc["Dialog.RestoreImpactIntegrity"],
            loc["Dialog.RestoreImpactReboot"]
        };

        return ShowWarning(
            loc["Dialog.RestoreConfirmTitle"],
            loc.Format("Dialog.RestoreConfirmMsg", driverCount, snapshotLabel),
            confirmText: loc["Dialog.RestoreConfirmBtn"],
            cancelText: loc["Dialog.CancelBtn"],
            bullets: bullets,
            bulletHeader: loc["Dialog.RestoreImpactHeader"]);
    }

    public static void ShowInfo(string title, string message)
    {
        var loc = LocalizationService.Instance;
        ShowInternal(KernDialogKind.Info, title, message, loc["Dialog.OkBtn"], null);
    }

    public static void ShowError(string title, string message)
    {
        var loc = LocalizationService.Instance;
        ShowInternal(KernDialogKind.Error, title, message, loc["Dialog.OkBtn"], null);
    }

    private static bool ShowInternal(
        KernDialogKind kind,
        string title,
        string message,
        string primaryText,
        string? secondaryText,
        string? bulletHeader = null,
        IReadOnlyList<string>? bullets = null)
    {
        bool result = false;

        void ShowOnUi()
        {
            var flow = LocalizationService.Instance.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            var dlg = new KernDialogWindow(kind, title, message, primaryText, secondaryText, bulletHeader, bullets, flow);
            var owner = Application.Current?.Windows.OfType<Window>()
                            .FirstOrDefault(w => w.IsActive && w.IsLoaded && w.IsVisible && w.WindowState != WindowState.Minimized)
                        ?? Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded && owner.IsVisible && owner.WindowState != WindowState.Minimized)
            {
                try
                {
                    dlg.Owner = owner;
                }
                catch (InvalidOperationException)
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }
            }
            else
            {
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            dlg.ShowDialog();
            result = dlg.PrimaryConfirmed;
        }

        if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
            Application.Current.Dispatcher.Invoke(ShowOnUi);
        else
            ShowOnUi();

        return result;
    }
}

using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SentinelDriver.App.ViewModels;
using SentinelDriver.App.Views;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Windows.UI.Notifications;

namespace SentinelDriver.App.Services;

/// <summary>
/// Self-terminating, strictly non-destructive live WPF verification harness invoked ONLY via
/// `--mv-verify-gui <outputDir>`. Captures real rendered screenshots of the built Release app
/// across Dark/Light/HighContrast themes, Mica/Acrylic backdrops, all 11 views in Arabic RTL,
/// Performance-Aware Guided Wizard, Ctrl+K Command Palette, KernDialogWindow, keyboard navigation,
/// UI Automation peer audit, Minimized-to-Tray Toast "Open" restore, and real WinRT Toast History probe.
/// </summary>
public static class MvGuiVerificationRunner
{
    public static async Task RunAsync(
        MainWindow window,
        MainViewModel viewModel,
        TrayService trayService,
        string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        var report = new Dictionary<string, object?>();
        var screenshots = new List<string>();
        var unnamedButtons = new List<string>();
        var a11ySummary = new Dictionary<string, object>();

        async Task PumpAsync(int delayMs = 240)
        {
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Task.Delay(delayMs);
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        }

        void CaptureElement(FrameworkElement element, string fileName)
        {
            element.UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(element);
            int width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX));
            int height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY));

            // Composite onto the active theme's base background brush first so DWM-transparent
            // Mica/Acrylic window regions render with authentic dark/light backing in RenderTargetBitmap!
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                Brush? bg = Application.Current?.TryFindResource("ApplicationBackgroundBrush") as Brush
                            ?? Application.Current?.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush
                            ?? Brushes.Black;
                dc.DrawRectangle(bg, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                var vb = new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
                dc.DrawRectangle(vb, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            }

            var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(dv);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            string path = Path.Combine(outputDir, fileName);
            using var fs = File.Create(path);
            encoder.Save(fs);
            screenshots.Add(fileName);
        }

        static string DescribeParentContext(DependencyObject node)
        {
            var chain = new List<string>();
            DependencyObject? cur = VisualTreeHelper.GetParent(node);
            int depth = 0;
            while (cur != null && depth < 5)
            {
                if (cur is FrameworkElement pfe)
                {
                    string label = pfe.GetType().Name;
                    if (!string.IsNullOrWhiteSpace(pfe.Name))
                        label += $"#{pfe.Name}";
                    else
                    {
                        string aid = System.Windows.Automation.AutomationProperties.GetAutomationId(pfe);
                        if (!string.IsNullOrWhiteSpace(aid))
                            label += $"[{aid}]";
                    }
                    chain.Add(label);
                    depth++;
                }
                cur = VisualTreeHelper.GetParent(cur);
            }
            return string.Join(" <- ", chain);
        }

        object AuditAccessibilityTree(DependencyObject root, string scopeName)
        {
            int interactiveCount = 0;
            int namedCount = 0;
            int focusableCount = 0;
            int enabledInteractiveCount = 0;
            int enabledFocusableCount = 0;
            var unnamedInScope = new List<object>();
            var nonFocusableInScope = new List<object>();
            var unnamedButtonsInScope = new List<string>();

            void Walk(DependencyObject node)
            {
                if (node is UIElement uiEl && uiEl.Visibility != Visibility.Visible)
                    return;

                bool isInteractive = (node is ButtonBase && node is not Wpf.Ui.Controls.CardControl) ||
                                     node is ComboBox or TextBoxBase or ListBox or Slider;
                // Ignore internal ScrollBar/InfoBar/CardExpander/ComboBox/TextBox/TitleBar template chrome
                if (isInteractive && node is FrameworkElement fe)
                {
                    bool isTemplateChrome = fe.TemplatedParent != null &&
                                            (fe.TemplatedParent is ScrollBar or ComboBox or TextBoxBase
                                             or Wpf.Ui.Controls.TextBox or Wpf.Ui.Controls.TitleBar
                                             or Wpf.Ui.Controls.InfoBar or Wpf.Ui.Controls.CardExpander
                                             or Expander);
                    if (!isTemplateChrome)
                    {
                        interactiveCount++;
                        var peer = UIElementAutomationPeer.CreatePeerForElement(fe);
                        string uiaName = peer?.GetName() ?? string.Empty;
                        string uiaControlType = peer?.GetAutomationControlType().ToString() ?? fe.GetType().Name;
                        string aid = System.Windows.Automation.AutomationProperties.GetAutomationId(fe) ?? string.Empty;
                        bool focusable = peer?.IsKeyboardFocusable() ?? fe.Focusable;
                        bool isTabStop = fe is Control ctrl && ctrl.IsTabStop;

                        if (fe.IsEnabled)
                        {
                            enabledInteractiveCount++;
                            if (focusable) enabledFocusableCount++;
                        }

                        if (focusable)
                        {
                            focusableCount++;
                        }
                        else
                        {
                            nonFocusableInScope.Add(new
                            {
                                Scope = scopeName,
                                Type = fe.GetType().Name,
                                ControlType = uiaControlType,
                                ElementName = fe.Name,
                                AutomationId = aid,
                                UiaName = uiaName,
                                IsEnabled = fe.IsEnabled,
                                Focusable = fe.Focusable,
                                IsTabStop = isTabStop,
                                ParentContext = DescribeParentContext(fe)
                            });
                        }

                        if (!string.IsNullOrWhiteSpace(uiaName))
                        {
                            namedCount++;
                        }
                        else
                        {
                            string dataContextHint = fe.DataContext?.GetType().Name ?? string.Empty;
                            unnamedInScope.Add(new
                            {
                                Scope = scopeName,
                                Type = fe.GetType().Name,
                                ControlType = uiaControlType,
                                ElementName = fe.Name,
                                AutomationId = aid,
                                IsEnabled = fe.IsEnabled,
                                DataContextType = dataContextHint,
                                ParentContext = DescribeParentContext(fe)
                            });
                            if (node is ButtonBase && node is not CheckBox && node is not RadioButton)
                            {
                                string desc = $"{scopeName}:{fe.GetType().Name}(Name='{fe.Name}', AutomationId='{aid}')";
                                unnamedButtonsInScope.Add(desc);
                                unnamedButtons.Add(desc);
                            }
                        }
                    }
                }

                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                    Walk(VisualTreeHelper.GetChild(node, i));
            }

            Walk(root);
            return new
            {
                InteractiveControls = interactiveCount,
                NamedControls = namedCount,
                UnnamedCount = interactiveCount - namedCount,
                KeyboardFocusableControls = focusableCount,
                NonFocusableCount = interactiveCount - focusableCount,
                EnabledInteractiveControls = enabledInteractiveCount,
                EnabledKeyboardFocusableControls = enabledFocusableCount,
                UnnamedInteractiveControls = unnamedInScope,
                NonFocusableInteractiveControls = nonFocusableInScope,
                UnnamedInteractiveButtons = unnamedButtonsInScope
            };
        }

        try
        {
            // Keep animations reduced during automated capture for deterministic crisp frames
            viewModel.AnimationMode = "Reduced";
            await viewModel.InitializeAsync();
            await PumpAsync(400);

            // 1. Themes & Backdrops (Dark Mica, Light Mica, Dark Acrylic, High Contrast)
            viewModel.SelectedLanguageCode = "tr-TR";
            viewModel.ThemeMode = "Dark";
            viewModel.BackdropMode = "Mica";
            window.SwitchPage("Dashboard", animateTransition: false);
            await PumpAsync(300);
            CaptureElement(window, "01_theme_dark_mica.png");

            viewModel.ThemeMode = "Light";
            await PumpAsync(300);
            CaptureElement(window, "02_theme_light_mica.png");

            viewModel.ThemeMode = "Dark";
            viewModel.BackdropMode = "Acrylic";
            await PumpAsync(300);
            CaptureElement(window, "03_theme_dark_acrylic.png");

            BrandThemeService.ApplyThemeAndBrandAccent("HighContrast");
            await PumpAsync(300);
            CaptureElement(window, "04_theme_highcontrast.png");

            // Restore Dark + Mica for Arabic RTL full 11-view audit
            viewModel.ThemeMode = "Dark";
            BrandThemeService.ApplyThemeAndBrandAccent("Dark");
            viewModel.BackdropMode = "Mica";
            await PumpAsync(250);

            // 2. Live Minimized-to-Tray + Toast "Open" (action=open) Restore Verification
            var hwndBeforeHide = new WindowInteropHelper(window).Handle;
            window.ShowInTaskbar = false;
            window.WindowState = WindowState.Minimized;
            window.Hide();
            await PumpAsync(180);
            bool hiddenStateConfirmed = !window.IsVisible && !window.ShowInTaskbar && window.WindowState == WindowState.Minimized;

            // Invoke the EXACT Toast activation handler wired to ToastNotification.Activated!
            trayService.HandleToastActivation("action=open");
            await PumpAsync(260);
            var hwndAfterRestore = new WindowInteropHelper(window).Handle;
            bool restoredStateConfirmed = hwndAfterRestore != IntPtr.Zero &&
                                          window.IsVisible &&
                                          window.ShowInTaskbar &&
                                          window.WindowState == WindowState.Normal;

            report["TrayToastRestoreLive"] = new
            {
                HwndBeforeHide = hwndBeforeHide.ToInt64(),
                HiddenStateConfirmed = hiddenStateConfirmed,
                HwndAfterRestore = hwndAfterRestore.ToInt64(),
                IsVisibleAfterRestore = window.IsVisible,
                ShowInTaskbarAfterRestore = window.ShowInTaskbar,
                WindowStateAfterRestore = window.WindowState.ToString(),
                Passed = hiddenStateConfirmed && restoredStateConfirmed
            };

            // 3. Keyboard Navigation & Ctrl+K Command Palette Verification
            bool ctrlKOpened = false;
            int paletteInitialCount = 0;
            int paletteFilteredCount = 0;
            bool escClosed = false;
            bool tabMovedFocus = false;
            bool shiftTabMovedFocus = false;

            window.Activate();
            window.Focus();
            await PumpAsync(150);

            // Test Tab & Shift+Tab focus traversal
            if (window.FindName("BtnToggleSidebar") is UIElement firstBtn)
            {
                firstBtn.Focus();
                await PumpAsync(80);
                var beforeTab = Keyboard.FocusedElement;
                firstBtn.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                await PumpAsync(80);
                var afterTab = Keyboard.FocusedElement;
                tabMovedFocus = afterTab != null && !ReferenceEquals(beforeTab, afterTab);

                if (afterTab is UIElement secondEl)
                {
                    secondEl.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
                    await PumpAsync(80);
                    var afterShiftTab = Keyboard.FocusedElement;
                    shiftTabMovedFocus = afterShiftTab != null && !ReferenceEquals(afterTab, afterShiftTab);
                }
            }

            // Test Ctrl+K open -> filter -> capture -> Escape close
            viewModel.OpenCommandPalette();
            await PumpAsync(220);
            ctrlKOpened = viewModel.IsCommandPaletteOpen;
            paletteInitialCount = viewModel.FilteredPaletteItems.Count;
            viewModel.CommandPaletteQuery = "Ayar";
            await PumpAsync(180);
            paletteFilteredCount = viewModel.FilteredPaletteItems.Count;
            CaptureElement(window, "12_command_palette_ctrl_k.png");

            // Dispatch real Escape key event to window
            var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            };
            window.RaiseEvent(escArgs);
            await PumpAsync(150);
            escClosed = !viewModel.IsCommandPaletteOpen;

            report["KeyboardAndCommandPalette"] = new
            {
                TabMovedFocus = tabMovedFocus,
                ShiftTabMovedFocus = shiftTabMovedFocus,
                CtrlKOpened = ctrlKOpened,
                PaletteInitialCount = paletteInitialCount,
                PaletteFilteredCount = paletteFilteredCount,
                EscapeClosedPalette = escClosed,
                Passed = tabMovedFocus && shiftTabMovedFocus && ctrlKOpened && paletteInitialCount >= 10 && paletteFilteredCount >= 1 && escClosed
            };

            // 4. All 11 Views in Arabic RTL (ar-SA) + Accessibility Tree Audit
            viewModel.SelectedLanguageCode = "ar-SA";
            await PumpAsync(300);
            bool rtlActive = window.FlowDirection == FlowDirection.RightToLeft;

            var rtlPages = new (string Key, string File)[]
            {
                ("Dashboard", "rtl_01_dashboard.png"),
                ("Updates", "rtl_02_updates.png"),
                ("Missing", "rtl_03_missing.png"),
                ("Oem", "rtl_04_oem.png"),
                ("Tuning", "rtl_05_tuning_msi.png"),
                ("Backup", "rtl_06_backup.png"),
                ("Console", "rtl_07_console.png"),
                ("Schedule", "rtl_08_schedule.png"),
                ("Wizard", "rtl_09_wizard_perf_optin.png"),
                ("Feedback", "rtl_10_feedback.png"),
                ("Settings", "rtl_11_settings.png")
            };

            a11ySummary["MainWindow"] = AuditAccessibilityTree(window, "MainWindow");

            foreach (var (key, file) in rtlPages)
            {
                window.SwitchPage(key, animateTransition: false);
                await PumpAsync(320);

                if (key == "Tuning")
                {
                    viewModel.SelectPerformanceTab("Msi");
                    await PumpAsync(320);
                    CaptureElement(window, "rtl_05_tuning_msi.png");
                    a11ySummary["TuningView_Msi"] = AuditAccessibilityTree(window, "TuningView_Msi");

                    viewModel.SelectPerformanceTab("Windows");
                    for (int w = 0; w < 15 && viewModel.IsBusy; w++) await Task.Delay(150);
                    await PumpAsync(380);
                    CaptureElement(window, "rtl_05b_tuning_windows.png");
                    a11ySummary["TuningView_Windows"] = AuditAccessibilityTree(window, "TuningView_Windows");

                    viewModel.SelectPerformanceTab("Memory");
                    for (int w = 0; w < 25 && viewModel.IsBusy; w++) await Task.Delay(150);
                    await PumpAsync(380);
                    CaptureElement(window, "rtl_05c_tuning_memory.png");
                    a11ySummary["TuningView_Memory"] = AuditAccessibilityTree(window, "TuningView_Memory");

                    viewModel.SelectPerformanceTab("Health");
                    await PumpAsync(380);
                    CaptureElement(window, "rtl_05d_tuning_health.png");
                    a11ySummary["TuningView_Health"] = AuditAccessibilityTree(window, "TuningView_Health");

                    viewModel.SelectPerformanceTab("Arch");
                    await PumpAsync(380);
                    CaptureElement(window, "rtl_05e_tuning_arch.png");
                    a11ySummary["TuningView_Arch"] = AuditAccessibilityTree(window, "TuningView_Arch");
                    continue;
                }

                if (key == "Wizard")
                {
                    // Expand Performance Opt-In and go to Step 3 so all 5 dynamic performance cards render in Arabic RTL!
                    viewModel.WizardIncludePerformanceTweaks = true;
                    await viewModel.RefreshWizardPerformanceOptionsAsync();
                    viewModel.WizardNext();
                    viewModel.WizardNext();
                    await PumpAsync(350);
                    CaptureElement(window, file);
                    a11ySummary["WizardView"] = AuditAccessibilityTree(window, "WizardView");

                    // Live A11Y-002 keyboard focus & Space toggle verification on an enabled Wizard CheckBox
                    var enabledCb = FindVisualDescendants<CheckBox>(window).FirstOrDefault(c => c.IsVisible && c.IsEnabled);
                    bool wizardCbFocused = false;
                    bool wizardCbToggledViaSpace = false;
                    if (enabledCb != null)
                    {
                        bool beforeState = enabledCb.IsChecked == true;
                        window.Activate();
                        enabledCb.Focus();
                        await PumpAsync(100);
                        wizardCbFocused = enabledCb.IsKeyboardFocused;
                        var src = PresentationSource.FromVisual(enabledCb);
                        if (src != null)
                        {
                            enabledCb.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, Key.Space) { RoutedEvent = UIElement.KeyDownEvent });
                            enabledCb.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, Key.Space) { RoutedEvent = UIElement.KeyUpEvent });
                            await PumpAsync(100);
                            wizardCbToggledViaSpace = (enabledCb.IsChecked == true) != beforeState;
                            // Restore original state
                            enabledCb.IsChecked = beforeState;
                        }
                    }
                    report["WizardKeyboardFocusVerification"] = new
                    {
                        EnabledCheckBoxFocused = wizardCbFocused,
                        EnabledCheckBoxToggledViaSpace = wizardCbToggledViaSpace
                    };
                    continue;
                }

                if (key == "Settings")
                {
                    viewModel.QuietHoursEnabled = false;
                    await PumpAsync(220);
                    a11ySummary["SettingsView_QuietHoursOff"] = AuditAccessibilityTree(window, "SettingsView_QuietHoursOff");

                    viewModel.QuietHoursEnabled = true;
                    await PumpAsync(220);
                    a11ySummary["SettingsView_QuietHoursOn"] = AuditAccessibilityTree(window, "SettingsView_QuietHoursOn");

                    // Live A11Y-002 keyboard focus verification on Combo_QuietStart -> Tab -> Combo_QuietEnd when enabled!
                    var quietStart = FindVisualDescendants<ComboBox>(window)
                        .FirstOrDefault(c => System.Windows.Automation.AutomationProperties.GetAutomationId(c) == "Combo_QuietStart");
                    var quietEnd = FindVisualDescendants<ComboBox>(window)
                        .FirstOrDefault(c => System.Windows.Automation.AutomationProperties.GetAutomationId(c) == "Combo_QuietEnd");
                    bool quietStartFocused = false;
                    bool quietEndFocusedViaTab = false;
                    if (quietStart != null && quietEnd != null)
                    {
                        window.Activate();
                        quietStart.Focus();
                        await PumpAsync(100);
                        quietStartFocused = quietStart.IsKeyboardFocused || quietStart.IsKeyboardFocusWithin;
                        quietStart.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                        await PumpAsync(100);
                        quietEndFocusedViaTab = quietEnd.IsKeyboardFocused || quietEnd.IsKeyboardFocusWithin;
                    }
                    report["SettingsQuietHoursKeyboardVerification"] = new
                    {
                        QuietStartFocusedWhenEnabled = quietStartFocused,
                        QuietEndFocusedViaTabWhenEnabled = quietEndFocusedViaTab
                    };

                    // Restore QuietHoursEnabled back to false
                    viewModel.QuietHoursEnabled = false;
                    await PumpAsync(150);
                }

                CaptureElement(window, file);
            }

            // 5. KernDialogWindow RTL Visual + Accessibility Audit (non-modal brief show)
            var loc = LocalizationService.Instance;
            var dlg = new KernDialogWindow(
                KernDialogKind.Elevation,
                loc["Dialog.UacTitle"],
                loc["Dialog.UacDefaultReason"],
                loc["Dialog.UacRelaunchBtn"],
                loc["Dialog.UacStayStandardBtn"],
                loc["Dialog.UacCapHeader"],
                new[] { loc["Dialog.UacCap1"], loc["Dialog.UacCap2"], loc["Dialog.UacCap3"] },
                FlowDirection.RightToLeft);
            dlg.Owner = window;
            dlg.Show();
            await PumpAsync(220);
            a11ySummary["KernDialogWindow"] = AuditAccessibilityTree(dlg, "KernDialogWindow");
            CaptureElement(dlg, "13_kern_dialog_uac_rtl.png");
            dlg.Close();

            // 6. Real Windows 11 WinRT Toast Runtime Probe (TOAST-001) — Silent & SystemDefault, DryRun, QuietHours, Action Center History + Desktop Screenshot
            var toastProbe = await RunLiveWinRtToastProbeAsync(outputDir);

            report["ArabicRtlFlowDirection"] = rtlActive;
            report["ScreenshotsCaptured"] = screenshots;
            report["AccessibilityAudit"] = a11ySummary;
            report["UnnamedInteractiveButtonsTotal"] = unnamedButtons.Count;
            report["UnnamedInteractiveButtons"] = unnamedButtons;
            report["LiveWinRtToastProbe"] = toastProbe;
            report["CompletedUtc"] = DateTimeOffset.UtcNow;

            string jsonPath = Path.Combine(outputDir, "mv_gui_audit.json");
            await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            string errPath = Path.Combine(outputDir, "mv_gui_audit_error.txt");
            await File.WriteAllTextAsync(errPath, ex.ToString());
        }
        finally
        {
            window.PrepareForExplicitExit();
            Application.Current?.Shutdown(0);
        }
    }

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var sub in FindVisualDescendants<T>(child))
                yield return sub;
        }
    }

    private static async Task<object> RunLiveWinRtToastProbeAsync(string outputDir)
    {
        try
        {
            var delivery = new NotificationDeliveryService(
                clock: () => new TimeOnly(14, 0),
                osStateProvider: () => OsUserNotificationState.AcceptsNotifications);

            var basePrefs = new NotificationPreferences
            {
                NotificationsEnabled = true,
                SoundMode = NotificationSoundMode.Silent,
                QuietHoursEnabled = false,
                SuppressInFullscreenOrGames = false
            };

            // 1. Real live Silent WinRT Toast dispatch
            var silentRes = delivery.Dispatch(
                $"{AppBrand.DisplayName} — Live Toast Verification (Silent)",
                "TOAST-001 controlled silent desktop notification verification.",
                NotificationCategory.DriverUpdates,
                NotificationSeverity.Important,
                basePrefs,
                dryRunSuppressOsPopup: false);

            // Wait ~1000ms for Windows 11 Shell/Action Center to render the visible banner in bottom-right corner
            await Task.Delay(1000);

            string? fullScreenCapture = null;
            string? cornerCapture = null;
            string? desktopCaptureError = null;
            try
            {
                var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
                using var fullBmp = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
                using (var g = System.Drawing.Graphics.FromImage(fullBmp))
                    g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, System.Drawing.CopyPixelOperation.SourceCopy);

                fullScreenCapture = Path.Combine(outputDir, "toast_visible_live.png");
                fullBmp.Save(fullScreenCapture, System.Drawing.Imaging.ImageFormat.Png);

                int cropW = Math.Min(540, bounds.Width);
                int cropH = Math.Min(360, bounds.Height);
                var cropRect = new System.Drawing.Rectangle(bounds.Width - cropW, bounds.Height - cropH, cropW, cropH);
                using var cornerBmp = fullBmp.Clone(cropRect, fullBmp.PixelFormat);
                cornerCapture = Path.Combine(outputDir, "toast_corner_live.png");
                cornerBmp.Save(cornerCapture, System.Drawing.Imaging.ImageFormat.Png);
            }
            catch (Exception capEx)
            {
                desktopCaptureError = $"{capEx.GetType().Name}: {capEx.Message}";
            }

            // 2. Real live SystemDefault audio policy WinRT Toast dispatch
            var defaultSoundRes = delivery.Dispatch(
                $"{AppBrand.DisplayName} — SystemDefault Policy Probe",
                "TOAST-001 SystemDefault audio XML dispatch check.",
                NotificationCategory.DriverUpdates,
                NotificationSeverity.Important,
                basePrefs with { SoundMode = NotificationSoundMode.SystemDefault },
                dryRunSuppressOsPopup: false);

            await Task.Delay(350);

            // 3. Dry-run honesty check (SimulatedDryRun — MUST NOT deliver OS popup)
            var dryRunRes = delivery.Dispatch(
                $"{AppBrand.DisplayName} — DryRun Check",
                "Must return SimulatedDryRun",
                NotificationCategory.DriverUpdates,
                NotificationSeverity.Info,
                basePrefs,
                dryRunSuppressOsPopup: true);

            // 4. Quiet Hours suppression check (Suppressed — QuietHours)
            var quietDelivery = new NotificationDeliveryService(
                clock: () => new TimeOnly(2, 0),
                osStateProvider: () => OsUserNotificationState.AcceptsNotifications);
            var quietRes = quietDelivery.Dispatch(
                "Quiet Hours Probe",
                "Must be suppressed",
                NotificationCategory.DriverUpdates,
                NotificationSeverity.Critical,
                basePrefs with { QuietHoursEnabled = true, QuietHoursStart = "23:00", QuietHoursEnd = "08:00" },
                dryRunSuppressOsPopup: false);

            // 5. Inspect HKCU AUMID registry registration & icon file
            string? regDisplayName = null;
            string? regIconUri = null;
            bool iconFileExists = false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\AppUserModelId\{AppBrand.AppUserModelId}", writable: false);
                regDisplayName = key?.GetValue("DisplayName")?.ToString();
                regIconUri = key?.GetValue("IconUri")?.ToString();
                iconFileExists = !string.IsNullOrWhiteSpace(regIconUri) && File.Exists(regIconUri);
            }
            catch { }

            // 6. Query Windows 11 Action Center History for KERN.SentinelDriver & clean up probe entries afterwards!
            int historyCount = 0;
            int historyCountAfterCleanup = 0;
            string? historyError = null;
            List<string> historyTags = new();
            try
            {
                var history = ToastNotificationManager.History.GetHistory(AppBrand.AppUserModelId);
                historyCount = history.Count;
                foreach (var item in history)
                    historyTags.Add($"{item.Group}/{item.Tag}");

                ToastNotificationManager.History.RemoveGroup(AppBrand.AppUserModelId, AppBrand.AppUserModelId);
                historyCountAfterCleanup = ToastNotificationManager.History.GetHistory(AppBrand.AppUserModelId).Count;
            }
            catch (Exception hex)
            {
                historyError = $"{hex.GetType().Name}: {hex.Message}";
            }

            return new
            {
                Aumid = AppBrand.AppUserModelId,
                RegistryDisplayName = regDisplayName,
                RegistryIconUri = regIconUri,
                IconFileExists = iconFileExists,
                XmlHasAppLogoOverride = silentRes.ToastXml.Contains("appLogoOverride", StringComparison.Ordinal),
                SilentDispatchOutcome = silentRes.Outcome.ToString(),
                SilentDispatchChannel = silentRes.Channel.ToString(),
                SilentDispatchError = silentRes.ErrorMessage,
                SilentXmlHasAudioSilentTrue = silentRes.ToastXml.Contains("<audio silent=\"true\" />", StringComparison.Ordinal),
                DefaultSoundDispatchOutcome = defaultSoundRes.Outcome.ToString(),
                DefaultSoundDispatchChannel = defaultSoundRes.Channel.ToString(),
                DefaultSoundXmlHasDefaultAudio = defaultSoundRes.ToastXml.Contains("ms-winsoundevent:Notification.Default", StringComparison.Ordinal),
                DryRunOutcome = dryRunRes.Outcome.ToString(),
                DryRunChannel = dryRunRes.Channel.ToString(),
                DryRunIsDelivered = dryRunRes.IsDelivered,
                QuietHoursSuppressOutcome = quietRes.Outcome.ToString(),
                QuietHoursSuppressReason = quietRes.SuppressReason.ToString(),
                ActionCenterHistoryCountBeforeCleanup = historyCount,
                ActionCenterHistoryCountAfterCleanup = historyCountAfterCleanup,
                ActionCenterHistoryTags = historyTags,
                ActionCenterHistoryError = historyError,
                DesktopFullScreenshotPath = fullScreenCapture,
                DesktopCornerScreenshotPath = cornerCapture,
                DesktopCaptureError = desktopCaptureError
            };
        }
        catch (Exception ex)
        {
            return new { Error = ex.ToString() };
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

/// <summary>
/// Targeted regression &amp; runtime-hardening suite for:
/// - Work Item 1: UAC Cancel Shutdown Bug (ElevationRelaunchService)
/// - Work Item 1B: Minimized-to-Tray Toast Activation &amp; Window Restore Lifecycle
/// - Work Item 2 (MV-001): Windows Toast Dry-Run Honesty Fix (SimulatedDryRun)
/// - Work Item 3 (MV-004): Culture-Independent powrprof.dll Power-Plan Detection
/// - Work Item 4: Performance-Aware Guided Wizard dynamic opt-in/opt-out filtering
/// </summary>
public sealed class RuntimeHardeningAndMvTests
{
    // =========================================================================
    // Work Item 1: UAC Cancel Shutdown Bug (ElevationRelaunchService)
    // =========================================================================

    private sealed class FakeElevatedStarter : IElevatedProcessStarter
    {
        private readonly Func<ProcessStartInfo, int?> _handler;
        public ProcessStartInfo? LastStartInfo { get; private set; }
        public int CallCount { get; private set; }

        public FakeElevatedStarter(Func<ProcessStartInfo, int?> handler) => _handler = handler;

        public int? StartElevatedProcess(ProcessStartInfo startInfo)
        {
            CallCount++;
            LastStartInfo = startInfo;
            return _handler(startInfo);
        }
    }

    [Fact]
    public void UacRelaunch_WhenLaunched_CallsShutdownOnceAndUsesRunAs()
    {
        int shutdownCalls = 0;
        var starter = new FakeElevatedStarter(_ => 4242);
        var svc = new ElevationRelaunchService(
            isElevated: () => false,
            getProcessPath: () => @"C:\Program Files\KERN\SentinelDriver.App.exe",
            processStarter: starter);

        var result = svc.TryRelaunchAsAdministrator(() => shutdownCalls++, "--elevated-relaunch");

        Assert.Equal(ElevationRelaunchOutcome.Launched, result.Outcome);
        Assert.True(result.DidLaunch);
        Assert.Equal(4242, result.LaunchedProcessId);
        Assert.Equal(1, shutdownCalls);
        Assert.Equal(1, starter.CallCount);
        Assert.Equal("runas", starter.LastStartInfo?.Verb);
        Assert.True(starter.LastStartInfo?.UseShellExecute);
    }

    [Fact]
    public void UacRelaunch_WhenCancelledByUser1223_NeverCallsShutdownAndKeepsAppRunning()
    {
        int shutdownCalls = 0;
        var starter = new FakeElevatedStarter(_ => throw new Win32Exception(ElevationRelaunchService.Win32ErrorCancelled, "The operation was canceled by the user."));
        var svc = new ElevationRelaunchService(
            isElevated: () => false,
            getProcessPath: () => @"C:\Program Files\KERN\SentinelDriver.App.exe",
            processStarter: starter);

        var result = svc.TryRelaunchAsAdministrator(() => shutdownCalls++);

        Assert.Equal(ElevationRelaunchOutcome.CancelledByUser, result.Outcome);
        Assert.True(result.WasCancelledByUser);
        Assert.False(result.DidLaunch);
        Assert.Equal(1223, result.NativeErrorCode);
        Assert.Equal(0, shutdownCalls);
    }

    [Fact]
    public void UacRelaunch_WhenProcessStartReturnsNullOrThrows_NeverCallsShutdown()
    {
        int shutdownCalls = 0;

        // 1. Process.Start returns null (no handle)
        var nullSvc = new ElevationRelaunchService(
            isElevated: () => false,
            getProcessPath: () => @"C:\KERN\SentinelDriver.App.exe",
            processStarter: new FakeElevatedStarter(_ => null));
        var nullRes = nullSvc.TryRelaunchAsAdministrator(() => shutdownCalls++);
        Assert.Equal(ElevationRelaunchOutcome.Failed, nullRes.Outcome);
        Assert.Equal(0, shutdownCalls);

        // 2. Unexpected exception
        var errSvc = new ElevationRelaunchService(
            isElevated: () => false,
            getProcessPath: () => @"C:\KERN\SentinelDriver.App.exe",
            processStarter: new FakeElevatedStarter(_ => throw new InvalidOperationException("Shell unavailable")));
        var errRes = errSvc.TryRelaunchAsAdministrator(() => shutdownCalls++);
        Assert.Equal(ElevationRelaunchOutcome.Failed, errRes.Outcome);
        Assert.Equal(0, shutdownCalls);

        // 3. Missing executable path
        var noExeSvc = new ElevationRelaunchService(
            isElevated: () => false,
            getProcessPath: () => null,
            processStarter: new FakeElevatedStarter(_ => 100));
        var noExeRes = noExeSvc.TryRelaunchAsAdministrator(() => shutdownCalls++);
        Assert.Equal(ElevationRelaunchOutcome.Failed, noExeRes.Outcome);
        Assert.Equal(0, shutdownCalls);

        // 4. Already elevated
        var alreadySvc = new ElevationRelaunchService(
            isElevated: () => true,
            getProcessPath: () => @"C:\KERN\SentinelDriver.App.exe",
            processStarter: new FakeElevatedStarter(_ => 100));
        var alreadyRes = alreadySvc.TryRelaunchAsAdministrator(() => shutdownCalls++);
        Assert.Equal(ElevationRelaunchOutcome.AlreadyElevated, alreadyRes.Outcome);
        Assert.Equal(0, shutdownCalls);
    }

    // =========================================================================
    // Work Item 1B & 2 (MV-001): Toast Activation, Tracker Leak-Free Cleanup,
    // Window Restore Transitions, and Dry-Run Honesty Fix (SimulatedDryRun)
    // =========================================================================

    private sealed class CapturingToastTransport : IWindowsToastTransport
    {
        public int CallCount { get; private set; }
        public Action<string>? LastOnActivated { get; private set; }

        public void ShowToastXml(string appUserModelId, string toastXml, Action<string>? onActivated = null)
        {
            CallCount++;
            LastOnActivated = onActivated;
        }
    }

    private sealed class FakeAumidRegistrar : IAppUserModelIdRegistrar
    {
        public int CallCount { get; private set; }
        public (bool Ready, string? Warning) EnsureRegistered(string appUserModelId, string displayName, string? iconPath = null)
        {
            CallCount++;
            return (true, null);
        }
    }

    private sealed class FakeRestorableWindow : IRestorableWindow
    {
        public bool IsVisible { get; set; }
        public bool ShowInTaskbar { get; set; }
        public RestorableWindowState State { get; set; }
        public bool Topmost { get; set; }
        public int ShowCalls { get; private set; }
        public int ActivateCalls { get; private set; }
        public int FocusCalls { get; private set; }
        public List<bool> TopmostTransitions { get; } = new();

        public void Show()
        {
            ShowCalls++;
            IsVisible = true;
        }

        public bool Activate()
        {
            ActivateCalls++;
            return true;
        }

        public bool Focus()
        {
            FocusCalls++;
            return true;
        }

        bool IRestorableWindow.Topmost
        {
            get => Topmost;
            set
            {
                Topmost = value;
                TopmostTransitions.Add(value);
            }
        }
    }

    [Fact]
    public void MV001_DryRunDispatch_ReturnsSimulatedDryRunAndNeverCallsOsTransport()
    {
        var transport = new CapturingToastTransport();
        var registrar = new FakeAumidRegistrar();
        var prefs = new NotificationPreferences { NotificationsEnabled = true };

        var svc = new NotificationDeliveryService(
            toastTransport: transport,
            aumidRegistrar: registrar,
            clock: () => new TimeOnly(14, 0),
            osStateProvider: () => OsUserNotificationState.AcceptsNotifications,
            defaultLogoPath: null);

        var result = svc.Dispatch(
            "KERN Scheduled Check",
            "0 updates, 0 missing",
            NotificationCategory.DriverUpdates,
            NotificationSeverity.Info,
            prefs,
            balloonFallback: null,
            dryRunSuppressOsPopup: true);

        Assert.Equal(NotificationDeliveryOutcome.SimulatedDryRun, result.Outcome);
        Assert.Equal(NotificationDeliveryChannel.None, result.Channel);
        Assert.False(result.IsDelivered);
        Assert.Equal(NotificationSuppressReason.None, result.SuppressReason);
        Assert.Contains("KERN Scheduled Check", result.ToastXml);
        Assert.Equal(0, transport.CallCount);
        Assert.Equal(0, registrar.CallCount);
    }

    [Fact]
    public void ToastActivation_InvokesRestoreOnOpenActionAndBodyTap_AndTrackerCleansUpWithoutLeak()
    {
        var transport = new CapturingToastTransport();
        var prefs = new NotificationPreferences { NotificationsEnabled = true };
        var svc = new NotificationDeliveryService(
            toastTransport: transport,
            aumidRegistrar: new FakeAumidRegistrar(),
            clock: () => new TimeOnly(14, 0),
            osStateProvider: () => OsUserNotificationState.AcceptsNotifications,
            defaultLogoPath: null);

        var activatedArgs = new List<string>();
        var result = svc.Dispatch(
            "KERN",
            "Minimized to tray",
            NotificationCategory.DriverUpdates,
            NotificationSeverity.Info,
            prefs,
            onActivated: args => activatedArgs.Add(args));

        Assert.Equal(NotificationDeliveryOutcome.Delivered, result.Outcome);
        Assert.NotNull(transport.LastOnActivated);

        // Both "Open" button ("action=open") AND body tap ("") must invoke restore cleanly!
        transport.LastOnActivated!("action=open");
        transport.LastOnActivated!(string.Empty);
        Assert.Equal(new[] { "action=open", "" }, activatedArgs);

        // Bounded ActiveToastTracker prevents GC collection while active and releases on Dismissed/Failed/Activated
        var tracker = new ActiveToastTracker<object>(maxCapacity: 3);
        var id1 = tracker.Track(new object());
        var id2 = tracker.Track(new object());
        var id3 = tracker.Track(new object());
        Assert.Equal(3, tracker.Count);

        // Capacity bound evicts oldest (id1) when 4th added
        var id4 = tracker.Track(new object());
        Assert.Equal(3, tracker.Count);
        Assert.False(tracker.Contains(id1));
        Assert.True(tracker.Contains(id4));

        // Releasing on Activated / Dismissed / Failed empties tracker completely (zero leak)
        Assert.True(tracker.Release(id2));
        Assert.True(tracker.Release(id3));
        Assert.True(tracker.Release(id4));
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void WindowRestorePolicy_RestoresHiddenMinimizedWindowToVisibleNormalForeground()
    {
        var win = new FakeRestorableWindow
        {
            IsVisible = false,
            ShowInTaskbar = false,
            State = RestorableWindowState.Minimized,
            Topmost = false
        };

        WindowRestorePolicy.RestoreAndActivate(win);

        Assert.True(win.ShowInTaskbar);
        Assert.True(win.IsVisible);
        Assert.Equal(RestorableWindowState.Normal, win.State);
        Assert.Equal(1, win.ShowCalls);
        Assert.Equal(1, win.ActivateCalls);
        Assert.Equal(1, win.FocusCalls);
        Assert.Equal(new[] { true, false }, win.TopmostTransitions);
        Assert.False(win.Topmost);
    }

    // =========================================================================
    // Work Item 3 (MV-004): Culture-Independent powrprof.dll Power-Plan Detection
    // =========================================================================

    [Theory]
    [InlineData("381b4222-f694-41f0-9685-ff5bb260df2e", "Dengeli", PowerPlanKind.Balanced, ArchitectureAlignmentVerdict.Aligned)]
    [InlineData("381b4222-f694-41f0-9685-ff5bb260df2e", "Ausbalanciert", PowerPlanKind.Balanced, ArchitectureAlignmentVerdict.Aligned)]
    [InlineData("381b4222-f694-41f0-9685-ff5bb260df2e", "متوازن", PowerPlanKind.Balanced, ArchitectureAlignmentVerdict.Aligned)]
    [InlineData("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "Yüksek Performans", PowerPlanKind.HighPerformance, ArchitectureAlignmentVerdict.RecommendedForAbTest)]
    [InlineData("a1841308-3541-4fab-bc81-f71556f20b4a", "Güç Tasarrufu", PowerPlanKind.PowerSaver, ArchitectureAlignmentVerdict.RecommendedForAbTest)]
    [InlineData("e9a42b02-d5df-448d-aa00-03f14749eb61", "Nihai Performans", PowerPlanKind.UltimatePerformance, ArchitectureAlignmentVerdict.RecommendedForAbTest)]
    [InlineData("11111111-2222-3333-4444-555555555555", "HP OMEN Custom Plan", PowerPlanKind.CustomOrOem, ArchitectureAlignmentVerdict.InformationalInconclusive)]
    public void MV004_PowerPlanDetection_ClassifiesStrictlyByGuidAcrossAllLocales(
        string guid, string localizedName, PowerPlanKind expectedKind, ArchitectureAlignmentVerdict expectedVerdict)
    {
        Assert.Equal(expectedKind, PowerPlanService.ClassifySchemeGuid(guid));

        var profile = DynamicSystemProfiler.BuildProfile(
            formFactor: SystemFormFactor.Laptop,
            powerSource: SystemPowerSource.AcPower,
            activePowerPlanName: localizedName,
            cpuVendor: "AMD",
            cpuName: "AMD Ryzen 7 8845HS",
            gpuTopology: GpuTopologyKind.Hybrid,
            hasAmdGpu: true, hasNvidiaGpu: true, hasIntelGpu: false,
            totalRamGb: 32, availableRamGb: 16,
            primaryStorageClass: StorageMediaClass.NVMe,
            hasWslOrDocker: false,
            monitorHz: 144, renderTier: 2,
            activePowerPlanGuid: guid,
            activePowerPlanKind: expectedKind,
            activePowerPlanProbeStatus: SystemProbeStatus.Confirmed);

        var bcd = new BcdAuditReport { Success = false, RequiresElevation = true, ProbeStatus = SystemProbeStatus.ElevationRequired };
        var knobs = ArchitectureAlignmentService.KernelKnobState.FromConfirmedValues(0, 0x02, 20, 10, 2, 0, 2);
        var matrix = ArchitectureAlignmentService.Evaluate(profile, bcd, knobs);
        var powerItem = matrix.Single(i => i.KnobKey == "Power_Cppc2");

        Assert.Equal(expectedVerdict, powerItem.Verdict);
        Assert.Contains(guid, powerItem.DetectedState, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(localizedName, powerItem.DetectedState);
        Assert.Equal(SystemProbeStatus.Confirmed, powerItem.ProbeStatus);
    }

    [Fact]
    public void MV004_PowerPlanDetection_ReturnsInformationalInconclusiveWhenApiUnavailable()
    {
        var profile = DynamicSystemProfiler.BuildProfile(
            formFactor: SystemFormFactor.Laptop,
            powerSource: SystemPowerSource.AcPower,
            activePowerPlanName: "",
            cpuVendor: "AMD",
            cpuName: "AMD Ryzen 7 8845HS",
            gpuTopology: GpuTopologyKind.Hybrid,
            hasAmdGpu: true, hasNvidiaGpu: true, hasIntelGpu: false,
            totalRamGb: 32, availableRamGb: 16,
            primaryStorageClass: StorageMediaClass.NVMe,
            hasWslOrDocker: false,
            monitorHz: 144, renderTier: 2,
            activePowerPlanGuid: "",
            activePowerPlanKind: PowerPlanKind.Unknown,
            activePowerPlanProbeStatus: SystemProbeStatus.Unavailable);

        var bcd = new BcdAuditReport { Success = false, ProbeStatus = SystemProbeStatus.Unavailable };
        var knobs = ArchitectureAlignmentService.KernelKnobState.FromConfirmedValues(0, 0x02, 20, 10, 2, 0, 2);
        var matrix = ArchitectureAlignmentService.Evaluate(profile, bcd, knobs);
        var powerItem = matrix.Single(i => i.KnobKey == "Power_Cppc2");

        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, powerItem.Verdict);
        Assert.Equal(SystemProbeStatus.Unavailable, powerItem.ProbeStatus);
    }

    [Fact]
    public void MV004_LiveWindowsPowrProf_ReadsActivePowerSchemeGuidWithoutEnglishAssumptions()
    {
        var live = PowerPlanService.Default.GetActivePowerPlan();
        Assert.True(live.IsConfirmed, "Expected powrprof.dll PowerGetActiveScheme to confirm active scheme GUID on Windows.");
        Assert.NotNull(live.SchemeGuid);
        Assert.NotEqual(Guid.Empty, live.SchemeGuid!.Value);
        Assert.NotEqual(PowerPlanKind.Unknown, live.Kind);
    }

    // =========================================================================
    // Work Item 4: Performance-Aware Guided Wizard Dynamic Opt-In / Opt-Out
    // =========================================================================

    [Fact]
    public void GuidedWizard_PerformanceOptInAndOptOut_RespectsSafetyLocksBatteryAndStorageClass()
    {
        var wizard = new WizardStateMachine();
        Assert.False(wizard.IncludePerformanceTweaks); // Default OFF for fast driver-only flow

        var acNvmeProfile = DynamicSystemProfiler.BuildProfile(
            SystemFormFactor.Laptop, SystemPowerSource.AcPower, "Dengeli",
            "AMD", "AMD Ryzen 7 8845HS", GpuTopologyKind.Hybrid,
            true, true, false, 32, 16, StorageMediaClass.NVMe, false, 144, 2,
            PowerPlanService.BalancedGuid.ToString("D"), PowerPlanKind.Balanced, SystemProbeStatus.Confirmed);

        var msiDevices = new[]
        {
            new MsiDeviceEntry { DeviceName = "NVIDIA RTX 4070", RiskLevel = MsiRiskLevel.SafeRecommended, MsiSupported = false },
            new MsiDeviceEntry { DeviceName = "AMD USB 3.10 eXtensible Host Controller", RiskLevel = MsiRiskLevel.HighRiskLocked, MsiSupported = false }
        };
        var lagSettings = new[]
        {
            new InputLagSetting { Key = "MMCSS_SystemResponsiveness", IsOptimal = false, CanToggle = true },
            new InputLagSetting { Key = "Windows_GameMode", IsOptimal = true, CanToggle = true }
        };
        var pressuredMemory = new MemoryStatusSnapshot
        {
            TotalMb = 32768, FreeMb = 512, StandbyMb = 14000, StandbyPercent = 42.7, ShouldRecommendPurge = true
        };
        var cleanupReport = new DriverCleanupScanReport
        {
            KernCacheBytes = 50_000_000,
            SupersededPackages = new[]
            {
                new SupersededDriverPackage { PublishedInfName = "oem12.inf", SizeBytes = 600_000_000, IsActiveOnDevice = false, IsProtectedCritical = false },
                new SupersededDriverPackage { PublishedInfName = "oem3.inf", SizeBytes = 10_000_000, IsActiveOnDevice = false, IsProtectedCritical = true }
            }
        };
        var bcd = new BcdAuditReport { Success = true, IsHealthyNativeTsc = true, ProbeStatus = SystemProbeStatus.Confirmed };
        var disks = new[] { new DiskHealthInfo { FriendlyName = "WD Black SN850X", HealthStatus = "Healthy", MediaClass = StorageMediaClass.NVMe } };

        wizard.PopulatePerformanceOptions(acNvmeProfile, msiDevices, lagSettings, pressuredMemory, cleanupReport, bcd, disks);

        // When opted OUT (default), visible options MUST be empty!
        Assert.Empty(wizard.GetVisiblePerformanceOptions());

        // When opted IN, all 5 safe categories appear dynamically tailored to profile
        wizard.IncludePerformanceTweaks = true;
        var visible = wizard.GetVisiblePerformanceOptions();
        Assert.Equal(5, visible.Count);

        var msiOpt = visible.Single(o => o.Kind == WizardPerformanceOptionKind.SafeMsiMode);
        Assert.True(msiOpt.IsEnabled);
        Assert.True(msiOpt.IsSelectedByDefault);
        Assert.True(msiOpt.RequiresElevation);
        Assert.True(msiOpt.RequiresReboot);
        Assert.Contains("1 USB xHCI locked", msiOpt.CurrentStateText);

        var lagOpt = visible.Single(o => o.Kind == WizardPerformanceOptionKind.WindowsLatencyPreset);
        Assert.True(lagOpt.IsEnabled);
        Assert.True(lagOpt.IsSelectedByDefault);

        var memOpt = visible.Single(o => o.Kind == WizardPerformanceOptionKind.StandbyMemoryPurge);
        Assert.True(memOpt.IsEnabled);
        Assert.True(memOpt.IsRecommended);
        Assert.True(memOpt.IsSelectedByDefault);

        var cleanOpt = visible.Single(o => o.Kind == WizardPerformanceOptionKind.SafeDriverStoreCleanup);
        Assert.True(cleanOpt.IsEnabled);
        Assert.False(cleanOpt.IsSelectedByDefault); // Conservative opt-in
        Assert.Contains("1 oem*.inf", cleanOpt.CurrentStateText); // Critical oem3.inf excluded!

        var healthOpt = visible.Single(o => o.Kind == WizardPerformanceOptionKind.HardwareHealthAndBcdSummary);
        Assert.True(healthOpt.IsLinkOnly);

        // Battery + HDD profile MUST disable Standby purge and NOT auto-select latency preset!
        var batteryHddProfile = DynamicSystemProfiler.BuildProfile(
            SystemFormFactor.Laptop, SystemPowerSource.Battery, "Dengeli",
            "Intel", "Intel Core i7", GpuTopologyKind.Integrated,
            false, false, true, 16, 8, StorageMediaClass.Hdd, false, 60, 2,
            PowerPlanService.BalancedGuid.ToString("D"), PowerPlanKind.Balanced, SystemProbeStatus.Confirmed);

        wizard.PopulatePerformanceOptions(batteryHddProfile, msiDevices, lagSettings, pressuredMemory, cleanupReport, bcd, disks);
        var batVisible = wizard.GetVisiblePerformanceOptions();
        Assert.False(batVisible.Single(o => o.Kind == WizardPerformanceOptionKind.StandbyMemoryPurge).IsEnabled);
        Assert.False(batVisible.Single(o => o.Kind == WizardPerformanceOptionKind.WindowsLatencyPreset).IsSelectedByDefault);
    }

    // =========================================================================
    // A11Y-001 & A11Y-002: Automated Accessibility Name & Keyboard Focus Guard
    // =========================================================================

    [Fact]
    public void A11Y001_A11Y002_AllCoreViewsHaveAccessibleNamesAndNoBrokenFocusLocks()
    {
        string repoRoot = TestRepositoryPath.ResolveRepositoryRoot();
        string appRoot = TestRepositoryPath.ResolveAppProjectDirectory();
        string viewsDir = Path.Combine(appRoot, "Views");
        Assert.True(Directory.Exists(viewsDir), $"Expected Views directory missing: {viewsDir}");

        var viewXamlFiles = Directory.EnumerateFiles(viewsDir, "*.xaml", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.True(viewXamlFiles.Count >= 12, $"Expected at least 12 view XAML files in {viewsDir}, found {viewXamlFiles.Count}.");

        var xamlFiles = new List<string> { Path.Combine(appRoot, "MainWindow.xaml") };
        xamlFiles.AddRange(viewXamlFiles);

        var unnamedOffenders = new List<string>();
        var focusOffenders = new List<string>();

        foreach (var file in xamlFiles)
        {
            Assert.True(File.Exists(file), $"Expected XAML missing: {file}");
            var doc = XDocument.Load(file);
            string rel = Path.GetRelativePath(repoRoot, file);

            foreach (var el in doc.Descendants())
            {
                string local = el.Name.LocalName;
                string? autoName = el.Attribute("AutomationProperties.Name")?.Value;
                string? contentAttr = el.Attribute("Content")?.Value;
                string? autoId = el.Attribute("AutomationProperties.AutomationId")?.Value ?? el.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value ?? "";

                bool mustHaveAutoName =
                    local is "ComboBox" or "ToggleSwitch" or "ListBox" or "Slider" ||
                    (local == "TextBox" && el.Attribute("IsReadOnly")?.Value != "True") ||
                    (local is "Button" or "ToggleButton" or "RadioButton" or "CheckBox" && string.IsNullOrWhiteSpace(contentAttr));

                if (mustHaveAutoName && string.IsNullOrWhiteSpace(autoName))
                {
                    // Checkboxes/Buttons/RadioButtons inside KernDialogWindow whose text is set in code-behind are verified separately
                    bool codeBehindNamedDialogButton = rel.EndsWith("KernDialogWindow.xaml", StringComparison.OrdinalIgnoreCase) &&
                                                       autoId is "BtnPrimary" or "BtnSecondary" or "BtnCloseX";
                    if (!codeBehindNamedDialogButton)
                        unnamedOffenders.Add($"{rel}:<{local} Id='{autoId}'>");
                }

                // No interactive control should accidentally disable keyboard focusability
                bool isInteractive = local is "Button" or "ToggleButton" or "RadioButton" or "CheckBox" or "ComboBox" or "ToggleSwitch" or "TextBox" or "ListBox" or "Slider";
                if (isInteractive)
                {
                    if (string.Equals(el.Attribute("Focusable")?.Value, "False", StringComparison.OrdinalIgnoreCase))
                        focusOffenders.Add($"{rel}:<{local} Id='{autoId}' Focusable='False'>");
                    if (string.Equals(el.Attribute("IsTabStop")?.Value, "False", StringComparison.OrdinalIgnoreCase))
                        focusOffenders.Add($"{rel}:<{local} Id='{autoId}' IsTabStop='False'>");
                }
            }
        }

        Assert.Empty(unnamedOffenders);
        Assert.Empty(focusOffenders);

        // Verify distinct Quiet Hours Start / End accessible labels exist across all 22 locales
        var loc = new LocalizationService();
        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var dict = loc.LoadLanguageDictionaryReadOnly(lang.Code);
            Assert.True(dict.TryGetValue("Notif.QuietHoursStartLabel", out var start) && !string.IsNullOrWhiteSpace(start), $"Missing QuietHoursStartLabel in {lang.Code}");
            Assert.True(dict.TryGetValue("Notif.QuietHoursEndLabel", out var end) && !string.IsNullOrWhiteSpace(end), $"Missing QuietHoursEndLabel in {lang.Code}");
            Assert.NotEqual(start, end);
        }
    }
}

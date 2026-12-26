using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.ViewModels;

/// <summary>
/// Efficiency-First Performance &amp; Hardware Health Suite extensions on MainViewModel:
/// - Adaptive High-Hz WPF rendering status &amp; mode selector
/// - 4-tab Performance hub (MSI &amp; Interrupts, Latency &amp; Windows + BCD, Memory &amp; Cleanup, Disk &amp; Battery Health)
/// - Dynamic System Profiler &amp; Real Before/After Snapshot Engine (including post-reboot verification)
/// - Smart Standby Cache Purge &amp; Safe Superseded DriverStore Cleanup
/// - Driverless NVMe/CIM S.M.A.R.T. &amp; Battery Health + Home Storage Health Summary
/// </summary>
public partial class MainViewModel
{
    private readonly DynamicSystemProfiler _systemProfiler = new();
    private readonly PerformanceSnapshotService _perfSnapshot = new();
    private readonly BcdAuditService _bcdAuditService = new();
    private readonly MemoryOptimizationService _memoryOpt = new();
    private readonly DriverCleanupService _driverCleanup = new();
    private readonly StorageHealthService _storageHealthService = new();
    private readonly BatteryHealthService _batteryHealthService = new();

    private bool _perfExtendedLoaded;
    private bool _healthLoaded;
    private PerformanceSnapshot? _baselineBeforeSnapshot;

    public event Action<string>? FrameRateModeChanged;

    // Adaptive High-Hz Rendering
    [ObservableProperty] private string _frameRateMode = "Adaptive";
    [ObservableProperty] private AdaptiveFrameRateDecision _adaptiveRefreshDecision = AdaptiveFrameRatePolicy.Evaluate(60, 2, true, false, false);
    [ObservableProperty] private string _adaptiveRefreshSummary = "60 Hz · Adaptive";

    // Optional Auto-Clean Setting (default false)
    [ObservableProperty] private bool _autoCleanSupersededAfterUpdate;

    // Performance 4-tab state (Tab 1 = IsTuningMsiTab, Tab 2 = IsTuningInputLagTab, Tab 3 = IsPerfMemoryTab, Tab 4 = IsPerfHealthTab)
    [ObservableProperty] private bool _isPerfMemoryTab;
    [ObservableProperty] private bool _isPerfHealthTab;

    // Dynamic Profiler
    [ObservableProperty] private DynamicSystemProfile _dynamicProfile = new();

    // Real Before/After Comparison Engine
    [ObservableProperty] private PerformanceComparisonReport? _lastComparisonReport;
    [ObservableProperty] private bool _hasComparisonReport;
    [ObservableProperty] private string _timerJitterText = "-";

    // BCD Health Auditor
    [ObservableProperty] private BcdAuditReport _bcdAuditReport = new();
    [ObservableProperty] private bool _hasBcdAnomalies;

    // Memory & Cleanup
    [ObservableProperty] private MemoryStatusSnapshot _memoryStatus = new();
    [ObservableProperty] private DriverCleanupScanReport _cleanupReport = new();
    [ObservableProperty] private string _memoryActionFeedback = string.Empty;
    [ObservableProperty] private string _cleanupActionFeedback = string.Empty;

    // Storage S.M.A.R.T. & Battery Health
    [ObservableProperty] private BatteryHealthInfo _batteryHealth = new();
    [ObservableProperty] private string _homeStorageHealthDescription = string.Empty;
    [ObservableProperty] private bool _hasStorageHealthWarning;
    [ObservableProperty] private bool _showSmartElevationNotice;

    public ObservableCollection<NamedOption> FrameRateModeChoices { get; } = new();
    public ObservableCollection<PerformanceDeltaRow> ComparisonRows { get; } = new();
    public ObservableCollection<BcdAuditFinding> BcdFindings { get; } = new();
    public ObservableCollection<SupersededDriverPackage> SupersededDriverPackages { get; } = new();
    public ObservableCollection<DiskHealthInfo> DiskHealthItems { get; } = new();

    private void InitializePerformanceSuite(AppSettings s)
    {
        FrameRateMode = string.IsNullOrWhiteSpace(s.FrameRateMode) ? "Adaptive" : s.FrameRateMode;
        AutoCleanSupersededAfterUpdate = s.AutoCleanSupersededAfterUpdate;
    }

    partial void OnFrameRateModeChanged(string value)
    {
        if (_isLoadingSettings) return;
        PersistSettings();
        FrameRateModeChanged?.Invoke(value);
    }

    partial void OnAutoCleanSupersededAfterUpdateChanged(bool value)
    {
        if (_isLoadingSettings) return;
        PersistSettings();
    }

    public void UpdateAdaptiveRefreshDecision(AdaptiveFrameRateDecision decision)
    {
        AdaptiveRefreshDecision = decision;
        AdaptiveRefreshSummary = decision.RenderModeLabel;
        if (!string.IsNullOrWhiteSpace(DynamicProfile.ContextSummary))
        {
            DynamicProfile = DynamicSystemProfiler.BuildProfile(
                DynamicProfile.FormFactor,
                DynamicProfile.PowerSource,
                DynamicProfile.ActivePowerPlanName,
                DynamicProfile.CpuVendor,
                DynamicProfile.CpuName,
                DynamicProfile.GpuTopology,
                DynamicProfile.HasAmdGpu,
                DynamicProfile.HasNvidiaGpu,
                DynamicProfile.HasIntelGpu,
                DynamicProfile.TotalRamGb,
                DynamicProfile.AvailableRamGb,
                DynamicProfile.PrimaryStorageClass,
                DynamicProfile.HasWslOrDocker,
                decision.MonitorHz,
                decision.RenderTier,
                DynamicProfile.ActivePowerPlanGuid,
                DynamicProfile.ActivePowerPlanKind,
                DynamicProfile.ActivePowerPlanProbeStatus);
        }
    }

    private void RebuildPerformanceLocalizedChoices()
    {
        var loc = LocalizationService.Instance;
        string savedFps = FrameRateMode;
        bool prev = _isLoadingSettings;
        _isLoadingSettings = true;

        FrameRateModeChoices.Clear();
        FrameRateModeChoices.Add(new NamedOption("Adaptive", loc["Settings.FpsAdaptive"]));
        FrameRateModeChoices.Add(new NamedOption("Native", loc["Settings.FpsNative"]));
        FrameRateModeChoices.Add(new NamedOption("PowerSaver60", loc["Settings.FpsPowerSaver"]));

        FrameRateMode = savedFps;
        _isLoadingSettings = prev;
        OnPropertyChanged(nameof(FrameRateMode));
        RefreshHomeStorageHealthSummary();
    }

    partial void OnIsTuningInputLagTabChanged(bool value)
    {
        if (!value) return;
        RefreshTimerResolutionQuiet();
        if (!_perfExtendedLoaded) _ = LoadPerformanceExtendedAsync();
    }

    partial void OnIsPerfMemoryTabChanged(bool value)
    {
        if (!value) return;
        _ = RefreshMemoryAndCleanupAsync();
    }

    partial void OnIsPerfHealthTabChanged(bool value)
    {
        if (!value) return;
        if (!_healthLoaded) _ = RefreshHardwareHealthAsync();
    }

    [RelayCommand]
    public void SelectPerformanceTab(string? tabKey)
    {
        string k = (tabKey ?? "Msi").Trim();
        IsTuningMsiTab = k.Equals("Msi", StringComparison.OrdinalIgnoreCase);
        IsTuningInputLagTab = k.Equals("Windows", StringComparison.OrdinalIgnoreCase) || k.Equals("InputLag", StringComparison.OrdinalIgnoreCase);
        IsPerfMemoryTab = k.Equals("Memory", StringComparison.OrdinalIgnoreCase);
        IsPerfHealthTab = k.Equals("Health", StringComparison.OrdinalIgnoreCase);
        IsPerfArchTab = k.Equals("Arch", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    public void OpenStorageHealth()
    {
        NavigateTo("Tuning");
        SelectPerformanceTab("Health");
    }

    private async Task LoadPerformanceExtendedAsync()
    {
        try
        {
            var prefs = SnapshotNotificationPreferences();
            var bcdTask = _bcdAuditService.AuditCurrentAsync();
            var healthTask = _healthLoaded
                ? Task.FromResult<IReadOnlyList<DiskHealthInfo>>(DiskHealthItems.ToList())
                : _storageHealthService.InspectDisksAsync(prefs.SmartTempWarningCelsius, prefs.SmartWearWarningPercent);
            var batTask = _healthLoaded ? Task.FromResult(BatteryHealth) : _batteryHealthService.InspectBatteryAsync();

            await Task.WhenAll(bcdTask, healthTask, batTask);

            ApplyBcdAudit(bcdTask.Result);

            if (!_healthLoaded)
            {
                ApplyHardwareHealth(healthTask.Result, batTask.Result);
                _healthLoaded = true;
            }

            string activePlan = PowerPlans.FirstOrDefault(p => p.IsActive)?.Name ?? string.Empty;
            DynamicProfile = await _systemProfiler.ProfileAsync(
                SystemInfo,
                DiskHealthItems.ToList(),
                activePlan,
                AdaptiveRefreshDecision.MonitorHz,
                AdaptiveRefreshDecision.RenderTier);

            MemoryStatus = MemoryOptimizationService.ReadMemoryStatus(DynamicProfile.PrimaryStorageClass, prefs.LowFreeRamWarningMb);
            RefreshArchitectureMatrix();

            // Check if a reboot-dependent change saved a PendingRebootBeforeSnapshot on a previous run
            var pendingBefore = _perfSnapshot.LoadPendingRebootBeforeSnapshot();
            if (pendingBefore != null)
            {
                var afterSnap = await CaptureCurrentPerformanceSnapshotAsync("After Reboot", includeJitter: false);
                ApplyComparisonReport(PerformanceSnapshotService.Compare(pendingBefore, afterSnap, isPostRebootVerified: true));
                _perfSnapshot.ClearPendingRebootBeforeSnapshot();
            }

            _perfExtendedLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.Warn("PerfSuite", $"Extended performance load warning: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task RefreshHardwareHealthAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var prefs = SnapshotNotificationPreferences();
            var disksTask = _storageHealthService.InspectDisksAsync(prefs.SmartTempWarningCelsius, prefs.SmartWearWarningPercent);
            var batTask = _batteryHealthService.InspectBatteryAsync();
            await Task.WhenAll(disksTask, batTask);

            ApplyHardwareHealth(disksTask.Result, batTask.Result);
            _healthLoaded = true;
            StatusMessage = LocalizationService.Instance["Status.Ready"];

            if (EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
        }
        catch (Exception ex)
        {
            _logger.Error("StorageHealth", "Hardware health scan failed.", ex);
            SurfaceErrorBanner("Hardware Health Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Lightweight initial storage health check on Home startup (read-only, zero background timer).
    /// </summary>
    private async Task LoadHomeStorageHealthQuietAsync()
    {
        try
        {
            var prefs = SnapshotNotificationPreferences();
            var disks = await _storageHealthService.InspectDisksAsync(prefs.SmartTempWarningCelsius, prefs.SmartWearWarningPercent);
            var bat = await _batteryHealthService.InspectBatteryAsync();
            ApplyHardwareHealth(disks, bat);
            _healthLoaded = true;
        }
        catch { }
    }

    private void ApplyHardwareHealth(IReadOnlyList<DiskHealthInfo> disks, BatteryHealthInfo battery)
    {
        DiskHealthItems.Clear();
        foreach (var d in disks) DiskHealthItems.Add(d);
        BatteryHealth = battery;
        ShowSmartElevationNotice = !IsElevated &&
            DiskHealthItems.Count > 0 &&
            DiskHealthItems.All(d => !d.TemperatureC.HasValue && !d.WearPercent.HasValue && !d.TotalBytesWrittenTb.HasValue);
        RefreshHomeStorageHealthSummary();
    }

    private void RefreshHomeStorageHealthSummary()
    {
        var loc = LocalizationService.Instance;
        if (DiskHealthItems.Count == 0)
        {
            HasStorageHealthWarning = false;
            HomeStorageHealthDescription = loc["Home.StoragePending"];
            return;
        }

        int warnCount = DiskHealthItems.Count(d => d.IsWarning);
        HasStorageHealthWarning = warnCount > 0;

        var primary = DiskHealthItems[0];
        string tempPart = primary.TemperatureC.HasValue ? $" · {primary.TemperatureC.Value} °C" : "";
        string lifePart = primary.RemainingLifePercent.HasValue ? $" · %{primary.RemainingLifePercent.Value}" : "";

        HomeStorageHealthDescription = warnCount > 0
            ? loc.Format("Home.StorageWarning", warnCount, primary.FriendlyName, primary.WarningReason)
            : loc.Format("Home.StorageHealthy", DiskHealthItems.Count, primary.FriendlyName, lifePart, tempPart);
    }

    [RelayCommand]
    public async Task RefreshBcdAuditAsync()
    {
        var report = await _bcdAuditService.AuditCurrentAsync();
        ApplyBcdAudit(report);
        StatusMessage = report.SummaryText;
    }

    [RelayCommand]
    public async Task RestoreBcdNativeTscAsync()
    {
        if (!HasBcdAnomalies) return;
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Perf.BcdAdminRequired"])) return;

        bool confirmed = Services.KernDialogService.ShowWarning(
            LocalizationService.Instance["Perf.BcdRestoreBtn"],
            LocalizationService.Instance["Perf.BcdRestoreConfirm"]);
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            var before = await CaptureCurrentPerformanceSnapshotAsync("Before BCD", includeJitter: false);
            var (ok, backupPath, msg) = await _bcdAuditService.RestoreNativeWindows11TscAsync(BcdAuditReport, _consoleLogger);
            StatusMessage = msg;
            if (ok)
            {
                _perfSnapshot.SavePendingRebootBeforeSnapshot(before);
                RebootRequired = true;
                RebootMessage = $"BCD backed up ({backupPath}) — Reboot required for native Windows 11 TSC.";
                ApplyBcdAudit(await _bcdAuditService.AuditCurrentAsync());
                var after = await CaptureCurrentPerformanceSnapshotAsync("After BCD", includeJitter: false);
                ApplyComparisonReport(PerformanceSnapshotService.Compare(before, after, isPostRebootVerified: false));
            }
            else
            {
                SurfaceErrorBanner("BCD Audit", msg);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyBcdAudit(BcdAuditReport report)
    {
        BcdAuditReport = report;
        BcdFindings.Clear();
        foreach (var f in report.Findings) BcdFindings.Add(f);
        HasBcdAnomalies = report.Success && report.Findings.Count > 0;
    }

    [RelayCommand]
    public async Task SetWin32PriorityPresetAsync(string? hexValue)
    {
        if (string.IsNullOrWhiteSpace(hexValue)) return;
        int val = hexValue.Trim().ToLowerInvariant() switch
        {
            "0x02" or "2" => 0x02,
            "0x26" or "38" => 0x26,
            "0x28" or "40" => 0x28,
            _ => 0x26
        };
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonWin32Prio"])) return;

        try
        {
            var before = await CaptureCurrentPerformanceSnapshotAsync("Before Win32Priority", includeJitter: false);
            _inputLag.SetWin32PrioritySeparation(val);
            await RefreshInputLagAsync();
            LoadScheduleAndBackups();
            var after = await CaptureCurrentPerformanceSnapshotAsync("After Win32Priority", includeJitter: false);
            ApplyComparisonReport(PerformanceSnapshotService.Compare(before, after, isPostRebootVerified: false));
            StatusMessage = $"Win32PrioritySeparation -> {InputLagTuningService.FormatPrioritySeparation(val)}";
        }
        catch (Exception ex)
        {
            SurfaceErrorBanner("Win32PrioritySeparation", ex.Message);
        }
    }

    [RelayCommand]
    public async Task MeasureBeforeAfterSnapshotAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            StatusMessage = LocalizationService.Instance["Perf.MeasuringJitter"];
            var snap = await CaptureCurrentPerformanceSnapshotAsync("Live Measurement", includeJitter: true);
            if (snap.TimerJitterMedianUs.HasValue)
                TimerJitterText = $"Median: {snap.TimerJitterMedianUs.Value:F0} µs · P99: {snap.TimerJitterP99Us ?? 0:F0} µs";

            if (_baselineBeforeSnapshot == null)
            {
                _baselineBeforeSnapshot = snap;
                ApplyComparisonReport(PerformanceSnapshotService.Compare(snap, snap, isPostRebootVerified: false));
                StatusMessage = LocalizationService.Instance["Perf.BaselineCaptured"];
            }
            else
            {
                ApplyComparisonReport(PerformanceSnapshotService.Compare(_baselineBeforeSnapshot, snap, isPostRebootVerified: false));
                _baselineBeforeSnapshot = snap;
                StatusMessage = LastComparisonReport?.SummaryText ?? LocalizationService.Instance["Status.Ready"];
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<PerformanceSnapshot> CaptureCurrentPerformanceSnapshotAsync(string label, bool includeJitter)
    {
        int msiEnabled = _allMsiRows.Count(r => r.MsiSupported);
        int msiEligible = _allMsiRows.Count(r => r.RiskLevel != MsiRiskLevel.HighRiskLocked);
        return await _perfSnapshot.CaptureSnapshotAsync(
            label,
            msiEnabled,
            msiEligible,
            CleanupReport,
            BcdAuditReport,
            DynamicProfile.PrimaryStorageClass,
            includeJitter);
    }

    private void ApplyComparisonReport(PerformanceComparisonReport report)
    {
        LastComparisonReport = report;
        ComparisonRows.Clear();
        foreach (var row in report.Rows) ComparisonRows.Add(row);
        HasComparisonReport = ComparisonRows.Count > 0;
    }

    [RelayCommand]
    public async Task RefreshMemoryAndCleanupAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var prefs = SnapshotNotificationPreferences();
            MemoryStatus = MemoryOptimizationService.ReadMemoryStatus(DynamicProfile.PrimaryStorageClass, prefs.LowFreeRamWarningMb);

            if (!_driversLoaded)
            {
                var (drivers, _) = await _inventory.ScanDevicesAsync(SystemInfo);
                _allInstalledDrivers = drivers;
                _driversLoaded = true;
            }

            var report = await _driverCleanup.ScanAsync(_allInstalledDrivers, _driverBackup);
            ApplyCleanupReport(report);
            StatusMessage = LocalizationService.Instance["Status.Ready"];

            if (EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
        }
        catch (Exception ex)
        {
            _logger.Error("CleanupScan", "Memory/DriverStore scan failed.", ex);
            SurfaceErrorBanner("Cleanup Scan Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyCleanupReport(DriverCleanupScanReport report)
    {
        CleanupReport = report;
        SupersededDriverPackages.Clear();
        foreach (var p in report.SupersededPackages) SupersededDriverPackages.Add(p);
        RefreshNotificationPolicyVisibility();
    }

    [RelayCommand]
    public async Task PurgeStandbyMemoryAsync()
    {
        if (IsBusy) return;
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Perf.StandbyAdminRequired"])) return;

        IsBusy = true;
        try
        {
            var beforeSnap = await CaptureCurrentPerformanceSnapshotAsync("Before Standby", includeJitter: false);
            var (ok, _, afterMem, msg) = await _memoryOpt.PurgeStandbyListAsync(DynamicProfile.PrimaryStorageClass, _consoleLogger);
            MemoryStatus = afterMem;
            MemoryActionFeedback = msg;
            StatusMessage = msg;

            if (ok)
            {
                var afterSnap = await CaptureCurrentPerformanceSnapshotAsync("After Standby", includeJitter: false);
                ApplyComparisonReport(PerformanceSnapshotService.Compare(beforeSnap, afterSnap, isPostRebootVerified: false));
            }
            else
            {
                SurfaceErrorBanner("Standby Cache", msg);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CleanKernTempCacheAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var (_, _, _, msg) = DriverCleanupService.CleanTemporaryCacheDirectory(SentinelPaths.DownloadCacheDir, _consoleLogger);
            CleanupActionFeedback = msg;
            StatusMessage = msg;
            var report = await _driverCleanup.ScanAsync(_allInstalledDrivers, _driverBackup);
            ApplyCleanupReport(report);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CleanSupersededDriversAsync()
    {
        if (IsBusy) return;
        var deletable = SupersededDriverPackages.Where(p => !p.IsActiveOnDevice && !p.IsProtectedCritical).ToList();
        if (deletable.Count == 0)
        {
            CleanupActionFeedback = LocalizationService.Instance["Perf.NoSupersededToClean"];
            return;
        }

        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Perf.CleanupAdminRequired"])) return;

        bool confirmed = Services.KernDialogService.ShowConfirm(
            LocalizationService.Instance["Perf.CleanSupersededBtn"],
            LocalizationService.Instance.Format("Perf.CleanupConfirmMsg", deletable.Count, SupersededDriverPackage.FormatBytes(deletable.Sum(d => d.SizeBytes))));
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            var beforeSnap = await CaptureCurrentPerformanceSnapshotAsync("Before DriverStore", includeJitter: false);
            var (_, _, _, summary) = await _driverCleanup.DeleteSupersededPackagesAsync(deletable, _consoleLogger);
            CleanupActionFeedback = summary;
            StatusMessage = summary;

            var afterReport = await _driverCleanup.ScanAsync(_allInstalledDrivers, _driverBackup);
            ApplyCleanupReport(afterReport);

            var afterSnap = await CaptureCurrentPerformanceSnapshotAsync("After DriverStore", includeJitter: false);
            ApplyComparisonReport(PerformanceSnapshotService.Compare(beforeSnap, afterSnap, isPostRebootVerified: false));
        }
        finally
        {
            IsBusy = false;
        }
    }
}

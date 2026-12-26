using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentinelDriver.App.Services;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.ViewModels;

/// <summary>
/// Windows 11 Architecture Alignment Matrix, 5-Metric Scientific A/B Benchmark Lab,
/// GlobalTimerResolutionRequests control, and Customizable Alerts &amp; Notifications engine.
/// </summary>
public partial class MainViewModel
{
    private readonly ArchitectureAlignmentService _archAlignmentService = new();
    private readonly ArchitectureBenchmarkService _archBenchmarkService = new();

    // 5th Performance Tab: Architecture & A/B Lab
    [ObservableProperty] private bool _isPerfArchTab;
    [ObservableProperty] private bool _isBenchmarkRunning;
    [ObservableProperty] private ArchitectureBenchmarkResult? _latestBenchmarkResult;
    [ObservableProperty] private ArchitectureBenchmarkResult? _savedBaselineA;
    [ObservableProperty] private ArchitectureAbComparison? _abComparison;
    [ObservableProperty] private bool _hasLatestBenchmark;
    [ObservableProperty] private bool _hasBaselineA;
    [ObservableProperty] private bool _hasAbComparison;
    [ObservableProperty] private string _primaryBenchmarkButtonText = string.Empty;
    [ObservableProperty] private bool _globalTimerResolutionEnabled;
    [ObservableProperty] private bool _canToggleGlobalTimer = true;
    [ObservableProperty] private string _globalTimerStatusText = string.Empty;
    [ObservableProperty] private string _benchmarkEnvironmentSummaryText = string.Empty;
    [ObservableProperty] private string _benchmarkDpcDisplayText = string.Empty;
    [ObservableProperty] private string _benchmarkAppCpuDisplayText = string.Empty;
    [ObservableProperty] private bool _showTimerFallbackDisclosure;
    [ObservableProperty] private string _timerFallbackDisclosureText = string.Empty;

    public ObservableCollection<ArchitectureAlignmentItem> ArchitectureAlignmentItems { get; } = new();
    public ObservableCollection<AbMetricDeltaRow> AbDeltaRows { get; } = new();

    // Customizable Alerts & Notifications Settings
    [ObservableProperty] private bool _notificationsEnabled = true;
    [ObservableProperty] private string _inAppAlertSeverityKey = "All";
    [ObservableProperty] private string _notificationSoundModeKey = "SystemDefault";

    [ObservableProperty] private bool _notifyDriverUpdates = true;
    [ObservableProperty] private bool _notifyInstallAndRollback = true;
    [ObservableProperty] private bool _notifyStorageAndBatteryHealth = true;
    [ObservableProperty] private bool _notifyMemoryPressure = true;
    [ObservableProperty] private bool _notifyDriverStoreCleanup = true;
    [ObservableProperty] private bool _notifyArchitectureAndBcd = true;

    [ObservableProperty] private int _smartTempWarningCelsius = 65;
    [ObservableProperty] private int _smartWearWarningPercent = 80;
    [ObservableProperty] private int _lowFreeRamWarningMb = 1024;
    [ObservableProperty] private int _driverStoreCleanupWarningMb = 1024;

    [ObservableProperty] private bool _quietHoursEnabled;
    [ObservableProperty] private string _quietHoursStart = "23:00";
    [ObservableProperty] private string _quietHoursEnd = "08:00";
    [ObservableProperty] private bool _suppressInFullscreenOrGames = true;

    [ObservableProperty] private string _notificationTestStatusText = string.Empty;
    [ObservableProperty] private bool _showMemoryPressureBanner = true;
    [ObservableProperty] private bool _showDriverStoreCleanupAlert;
    [ObservableProperty] private bool _showBcdAlertBanner;

    public ObservableCollection<NamedOption> AlertSeverityChoices { get; } = new();
    public ObservableCollection<NamedOption> NotificationSoundChoices { get; } = new();

    public IReadOnlyList<int> SmartTempThresholdOptions { get; } = new[] { 50, 55, 60, 65, 70, 75, 80, 85 };
    public IReadOnlyList<int> SmartWearThresholdOptions { get; } = new[] { 50, 60, 70, 75, 80, 85, 90, 95 };
    public IReadOnlyList<int> LowRamThresholdOptions { get; } = new[] { 256, 512, 768, 1024, 1536, 2048, 3072, 4096 };
    public IReadOnlyList<int> DriverStoreThresholdOptions { get; } = new[] { 256, 512, 1024, 1536, 2048, 3072, 4096, 6144, 8192, 10240 };
    public IReadOnlyList<string> QuietHoursTimeOptions { get; } = Enumerable.Range(0, 24).Select(h => $"{h:D2}:00").ToList();

    private void InitializeArchAndNotifications(AppSettings s)
    {
        var n = (s.Notifications ?? new NotificationPreferences()).Normalize();
        NotificationsEnabled = n.NotificationsEnabled;
        InAppAlertSeverityKey = n.InAppAlertSeverity.ToString();
        NotificationSoundModeKey = n.SoundMode.ToString();

        NotifyDriverUpdates = n.NotifyDriverUpdates;
        NotifyInstallAndRollback = n.NotifyInstallAndRollback;
        NotifyStorageAndBatteryHealth = n.NotifyStorageAndBatteryHealth;
        NotifyMemoryPressure = n.NotifyMemoryPressure;
        NotifyDriverStoreCleanup = n.NotifyDriverStoreCleanup;
        NotifyArchitectureAndBcd = n.NotifyArchitectureAndBcd;

        SmartTempWarningCelsius = n.SmartTempWarningCelsius;
        SmartWearWarningPercent = n.SmartWearWarningPercent;
        LowFreeRamWarningMb = n.LowFreeRamWarningMb;
        DriverStoreCleanupWarningMb = n.DriverStoreCleanupWarningMb;

        QuietHoursEnabled = n.QuietHoursEnabled;
        QuietHoursStart = n.QuietHoursStart;
        QuietHoursEnd = n.QuietHoursEnd;
        SuppressInFullscreenOrGames = n.SuppressInFullscreenOrGames;

        var savedBase = _archBenchmarkService.LoadBaseline();
        if (savedBase != null)
        {
            SavedBaselineA = savedBase;
            LatestBenchmarkResult = savedBase;
            HasBaselineA = true;
            HasLatestBenchmark = true;
            RefreshBenchmarkDerivedDisplayTexts(savedBase);
        }

        RefreshGlobalTimerUiState();
        RefreshPrimaryBenchmarkButtonText();
    }

    public NotificationPreferences SnapshotNotificationPreferences()
    {
        var sev = Enum.TryParse<AlertSeverityFilter>(InAppAlertSeverityKey, true, out var parsedSev)
            ? parsedSev
            : AlertSeverityFilter.All;
        var snd = Enum.TryParse<NotificationSoundMode>(NotificationSoundModeKey, true, out var parsedSnd)
            ? parsedSnd
            : NotificationSoundMode.SystemDefault;

        return new NotificationPreferences
        {
            NotificationsEnabled = NotificationsEnabled,
            InAppAlertSeverity = sev,
            SoundMode = snd,
            NotifyDriverUpdates = NotifyDriverUpdates,
            NotifyInstallAndRollback = NotifyInstallAndRollback,
            NotifyStorageAndBatteryHealth = NotifyStorageAndBatteryHealth,
            NotifyMemoryPressure = NotifyMemoryPressure,
            NotifyDriverStoreCleanup = NotifyDriverStoreCleanup,
            NotifyArchitectureAndBcd = NotifyArchitectureAndBcd,
            SmartTempWarningCelsius = SmartTempWarningCelsius,
            SmartWearWarningPercent = SmartWearWarningPercent,
            LowFreeRamWarningMb = LowFreeRamWarningMb,
            DriverStoreCleanupWarningMb = DriverStoreCleanupWarningMb,
            QuietHoursEnabled = QuietHoursEnabled,
            QuietHoursStart = QuietHoursStart,
            QuietHoursEnd = QuietHoursEnd,
            SuppressInFullscreenOrGames = SuppressInFullscreenOrGames
        }.Normalize();
    }

    private void OnNotificationPrefChanged()
    {
        if (_isLoadingSettings) return;
        PersistSettings();
        RefreshNotificationPolicyVisibility();
    }

    partial void OnNotificationsEnabledChanged(bool value) => OnNotificationPrefChanged();
    partial void OnInAppAlertSeverityKeyChanged(string value) => OnNotificationPrefChanged();
    partial void OnNotificationSoundModeKeyChanged(string value) => OnNotificationPrefChanged();
    partial void OnNotifyDriverUpdatesChanged(bool value) => OnNotificationPrefChanged();
    partial void OnNotifyInstallAndRollbackChanged(bool value) => OnNotificationPrefChanged();
    partial void OnNotifyStorageAndBatteryHealthChanged(bool value) => OnNotificationPrefChanged();
    partial void OnNotifyMemoryPressureChanged(bool value) => OnNotificationPrefChanged();
    partial void OnNotifyDriverStoreCleanupChanged(bool value) => OnNotificationPrefChanged();
    partial void OnNotifyArchitectureAndBcdChanged(bool value) => OnNotificationPrefChanged();
    partial void OnSmartTempWarningCelsiusChanged(int value) => OnNotificationPrefChanged();
    partial void OnSmartWearWarningPercentChanged(int value) => OnNotificationPrefChanged();
    partial void OnLowFreeRamWarningMbChanged(int value)
    {
        OnNotificationPrefChanged();
        if (!_isLoadingSettings)
            MemoryStatus = MemoryOptimizationService.ReadMemoryStatus(DynamicProfile.PrimaryStorageClass, value);
    }
    partial void OnDriverStoreCleanupWarningMbChanged(int value) => OnNotificationPrefChanged();
    partial void OnQuietHoursEnabledChanged(bool value) => OnNotificationPrefChanged();
    partial void OnQuietHoursStartChanged(string value) => OnNotificationPrefChanged();
    partial void OnQuietHoursEndChanged(string value) => OnNotificationPrefChanged();
    partial void OnSuppressInFullscreenOrGamesChanged(bool value) => OnNotificationPrefChanged();

    private void RefreshNotificationPolicyVisibility()
    {
        var prefs = SnapshotNotificationPreferences();
        var memSeverity = MemoryStatus.ShouldRecommendPurge ? NotificationSeverity.Important : NotificationSeverity.Info;
        ShowMemoryPressureBanner = NotificationPolicyService.ShouldShowInAppAlert(
            NotificationCategory.MemoryPressure, memSeverity, prefs);

        ShowDriverStoreCleanupAlert = NotificationPolicyService.ShouldAlertDriverStoreCleanup(
            CleanupReport.SupersededTotalBytes, prefs);

        ShowBcdAlertBanner = HasBcdAnomalies && NotificationPolicyService.ShouldShowInAppAlert(
            NotificationCategory.ArchitectureAndBcd, NotificationSeverity.Important, prefs);
    }

    private void RebuildArchAndNotificationLocalizedChoices()
    {
        var loc = LocalizationService.Instance;
        string savedSev = InAppAlertSeverityKey;
        string savedSnd = NotificationSoundModeKey;
        bool prev = _isLoadingSettings;
        _isLoadingSettings = true;

        AlertSeverityChoices.Clear();
        AlertSeverityChoices.Add(new NamedOption("All", loc["Notif.SevAll"]));
        AlertSeverityChoices.Add(new NamedOption("ImportantAndCritical", loc["Notif.SevImportant"]));
        AlertSeverityChoices.Add(new NamedOption("CriticalOnly", loc["Notif.SevCritical"]));

        NotificationSoundChoices.Clear();
        NotificationSoundChoices.Add(new NamedOption("SystemDefault", loc["Notif.SoundDefault"]));
        NotificationSoundChoices.Add(new NamedOption("Silent", loc["Notif.SoundSilent"]));

        InAppAlertSeverityKey = savedSev;
        NotificationSoundModeKey = savedSnd;
        _isLoadingSettings = prev;
        OnPropertyChanged(nameof(InAppAlertSeverityKey));
        OnPropertyChanged(nameof(NotificationSoundModeKey));
        RefreshPrimaryBenchmarkButtonText();
        RefreshGlobalTimerUiState();
        RefreshBenchmarkDerivedDisplayTexts(LatestBenchmarkResult);
    }

    partial void OnIsPerfArchTabChanged(bool value)
    {
        if (!value) return;
        if (!_perfExtendedLoaded) _ = LoadPerformanceExtendedAsync();
        else RefreshArchitectureMatrix();
    }

    private void RefreshPrimaryBenchmarkButtonText()
    {
        var loc = LocalizationService.Instance;
        PrimaryBenchmarkButtonText = HasBaselineA ? loc["Arch.RunCandidateB"] : loc["Arch.RunBaselineA"];
    }

    private void RefreshGlobalTimerUiState()
    {
        var loc = LocalizationService.Instance;
        var reg = InputLagTuningService.ReadGlobalTimerResolutionRequestsState();
        CanToggleGlobalTimer = reg.IsConfirmed;

        if (reg.IsUnreadable)
        {
            GlobalTimerResolutionEnabled = false;
            GlobalTimerStatusText = loc.Format("Arch.GlobalTimerUnreadable", reg.State.ToString());
            return;
        }

        bool enabled = reg.IsPresent && reg.Value == 1;
        GlobalTimerResolutionEnabled = enabled;
        GlobalTimerStatusText = reg.IsMissing
            ? loc["Arch.GlobalTimerDefaultMissing"]
            : enabled
                ? loc["Arch.GlobalTimerEnabled"]
                : loc["Arch.GlobalTimerDisabled"];
    }

    private void RefreshBenchmarkDerivedDisplayTexts(ArchitectureBenchmarkResult? bench)
    {
        var loc = LocalizationService.Instance;
        if (bench == null)
        {
            BenchmarkEnvironmentSummaryText = string.Empty;
            BenchmarkDpcDisplayText = string.Empty;
            BenchmarkAppCpuDisplayText = string.Empty;
            ShowTimerFallbackDisclosure = false;
            TimerFallbackDisclosureText = string.Empty;
            return;
        }

        string timerMethodLabel = ArchitectureBenchmarkService.FormatTimerMethodLabel(bench.TimerMeasurementMethod);
        ShowTimerFallbackDisclosure = bench.UsedTimerFallback;
        TimerFallbackDisclosureText = bench.UsedTimerFallback
            ? loc.Format("Arch.TimerFallbackDisclosure", timerMethodLabel)
            : string.Empty;

        var env = bench.Environment;
        string osText = string.IsNullOrWhiteSpace(env.OsBuild)
            ? Environment.OSVersion.Version.Build.ToString()
            : $"Build {env.OsBuild}";
        string archText = string.IsNullOrWhiteSpace(env.ProcessorArchitecture)
            ? System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString()
            : env.ProcessorArchitecture;
        int cores = env.LogicalCoreCount > 0 ? env.LogicalCoreCount : Environment.ProcessorCount;
        string powerText = string.IsNullOrWhiteSpace(bench.PowerSourceLabel)
            ? ArchitectureBenchmarkService.FormatPowerSourceLabel(bench.PowerSource)
            : bench.PowerSourceLabel;

        BenchmarkEnvironmentSummaryText = loc.Format(
            "Arch.EnvMetadataFormat",
            osText,
            archText,
            cores,
            powerText,
            timerMethodLabel,
            env.QpcMeasuredBatches,
            env.TimerMeasuredSamples,
            env.DispatchMeasuredRounds,
            env.DpcSampleCount,
            env.TotalMeasurementDurationMs);

        if (bench.HasCounterTelemetry && bench.DpcTimePercent.HasValue && bench.InterruptTimePercent.HasValue)
        {
            BenchmarkDpcDisplayText =
                $"DPC {bench.DpcTimePercent.Value:F2}% (max {bench.DpcTimeMaxPercent ?? bench.DpcTimePercent.Value:F2}%) · Intr {bench.InterruptTimePercent.Value:F2}% · {bench.InterruptsPerSec ?? 0:N0}/s (n={Math.Max(1, bench.DpcSampleCount)})";
        }
        else
        {
            BenchmarkDpcDisplayText = loc["Arch.Unavailable"];
        }

        BenchmarkAppCpuDisplayText = $"{bench.EffectiveAppProcessCpuOverheadPercent:F3}% · {powerText}";
    }

    [RelayCommand]
    public void RefreshArchitectureMatrix()
    {
        RefreshGlobalTimerUiState();
        var items = _archAlignmentService.EvaluateLive(DynamicProfile, BcdAuditReport);
        ArchitectureAlignmentItems.Clear();
        foreach (var item in items) ArchitectureAlignmentItems.Add(item);
        RefreshNotificationPolicyVisibility();
    }

    [RelayCommand]
    public async Task RunArchBenchmarkAsync()
    {
        if (IsBusy || IsBenchmarkRunning) return;
        IsBusy = true;
        IsBenchmarkRunning = true;
        try
        {
            var loc = LocalizationService.Instance;
            StatusMessage = loc["Arch.RunningBench"];
            string label = HasBaselineA ? "Comparison Run (B)" : "Baseline Run (A)";
            var result = await _archBenchmarkService.RunFiveMetricBenchmarkAsync(label);

            LatestBenchmarkResult = result;
            HasLatestBenchmark = true;
            RefreshBenchmarkDerivedDisplayTexts(result);

            if (!HasBaselineA || SavedBaselineA == null)
            {
                SavedBaselineA = result;
                HasBaselineA = true;
                _archBenchmarkService.SaveBaseline(result);
                AbComparison = null;
                AbDeltaRows.Clear();
                HasAbComparison = false;
                StatusMessage = loc["Arch.BaselineSaved"];
            }
            else
            {
                var comp = ArchitectureBenchmarkService.Compare(SavedBaselineA, result);
                AbComparison = comp;
                AbDeltaRows.Clear();
                foreach (var row in comp.Rows) AbDeltaRows.Add(row);
                HasAbComparison = true;
                StatusMessage = $"{comp.VerdictLabel} — {comp.SummaryText}";
            }

            RefreshPrimaryBenchmarkButtonText();
            RefreshArchitectureMatrix();
        }
        catch (Exception ex)
        {
            _logger.Error("ArchBench", "5-metric benchmark failed.", ex);
            SurfaceErrorBanner("A/B Benchmark Error", ex.Message);
        }
        finally
        {
            IsBenchmarkRunning = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void ResetArchBaseline()
    {
        _archBenchmarkService.ClearBaseline();
        SavedBaselineA = null;
        LatestBenchmarkResult = null;
        AbComparison = null;
        AbDeltaRows.Clear();
        HasBaselineA = false;
        HasLatestBenchmark = false;
        HasAbComparison = false;
        RefreshBenchmarkDerivedDisplayTexts(null);
        RefreshPrimaryBenchmarkButtonText();
        StatusMessage = LocalizationService.Instance["Arch.BaselineCleared"];
    }

    [RelayCommand]
    public async Task ToggleGlobalTimerResolutionAsync()
    {
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Arch.GlobalTimerAdminReason"], "GlobalTimerResolutionRequests"))
            return;

        bool targetEnable = !GlobalTimerResolutionEnabled;
        try
        {
            var before = await CaptureCurrentPerformanceSnapshotAsync("Before GlobalTimer", includeJitter: false);
            _inputLag.SetGlobalTimerResolutionRequests(targetEnable);
            _perfSnapshot.SavePendingRebootBeforeSnapshot(before);
            RefreshGlobalTimerUiState();
            RefreshArchitectureMatrix();
            LoadScheduleAndBackups();
            RebootRequired = true;
            RebootMessage = $"GlobalTimerResolutionRequests -> {(targetEnable ? 1 : 0)} (reboot required).";
            StatusMessage = RebootMessage;
        }
        catch (Exception ex)
        {
            SurfaceErrorBanner("GlobalTimerResolutionRequests", ex.Message);
        }
    }

    [RelayCommand]
    public void SendTestPolicyNotification()
    {
        var loc = LocalizationService.Instance;
        var prefs = SnapshotNotificationPreferences();
        var result = _tray.ShowPolicyAwareNotification(
            $"{AppBrand.DisplayName} — {loc["Notif.TestTitle"]}",
            loc["Notif.TestBody"],
            NotificationCategory.DriverUpdates,
            NotificationSeverity.Important,
            prefs);

        NotificationTestStatusText = result.Outcome switch
        {
            NotificationDeliveryOutcome.Delivered => loc["Notif.TestSentOk"],
            NotificationDeliveryOutcome.DeliveredViaFallback => loc["Notif.TestSentFallback"],
            NotificationDeliveryOutcome.Suppressed => loc.Format("Notif.TestSuppressed", NotificationPolicyService.FormatSuppressReason(result.SuppressReason)),
            _ => loc.Format("Notif.TestFailed", string.IsNullOrWhiteSpace(result.ErrorMessage) ? "Unknown error" : result.ErrorMessage)
        };
        StatusMessage = NotificationTestStatusText;
    }

    [RelayCommand]
    public void ResetNotificationDefaults()
    {
        bool prev = _isLoadingSettings;
        _isLoadingSettings = true;
        var def = new NotificationPreferences();
        NotificationsEnabled = def.NotificationsEnabled;
        InAppAlertSeverityKey = def.InAppAlertSeverity.ToString();
        NotificationSoundModeKey = def.SoundMode.ToString();
        NotifyDriverUpdates = def.NotifyDriverUpdates;
        NotifyInstallAndRollback = def.NotifyInstallAndRollback;
        NotifyStorageAndBatteryHealth = def.NotifyStorageAndBatteryHealth;
        NotifyMemoryPressure = def.NotifyMemoryPressure;
        NotifyDriverStoreCleanup = def.NotifyDriverStoreCleanup;
        NotifyArchitectureAndBcd = def.NotifyArchitectureAndBcd;
        SmartTempWarningCelsius = def.SmartTempWarningCelsius;
        SmartWearWarningPercent = def.SmartWearWarningPercent;
        LowFreeRamWarningMb = def.LowFreeRamWarningMb;
        DriverStoreCleanupWarningMb = def.DriverStoreCleanupWarningMb;
        QuietHoursEnabled = def.QuietHoursEnabled;
        QuietHoursStart = def.QuietHoursStart;
        QuietHoursEnd = def.QuietHoursEnd;
        SuppressInFullscreenOrGames = def.SuppressInFullscreenOrGames;
        _isLoadingSettings = prev;

        PersistSettings();
        RefreshNotificationPolicyVisibility();
        NotificationTestStatusText = LocalizationService.Instance["Notif.ResetDone"];
        StatusMessage = NotificationTestStatusText;
    }

    [RelayCommand]
    public void PromptElevationDialog()
    {
        if (IsElevated) return;
        var loc = LocalizationService.Instance;
        bool relaunch = KernDialogService.ShowElevationRequired(
            loc["Dialog.UacTitle"],
            loc["Dialog.UacDefaultReason"]);
        if (relaunch)
            RelaunchAsAdmin();
    }
}

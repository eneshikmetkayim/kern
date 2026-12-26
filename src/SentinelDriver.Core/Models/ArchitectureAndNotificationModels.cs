namespace SentinelDriver.Core.Models;

// =========================================================================
// Part 1: Windows 11 Architecture Alignment & 5-Metric Scientific A/B Lab
// =========================================================================

public enum ArchitectureAlignmentVerdict
{
    Aligned,
    RecommendedForAbTest,
    LockedByPlatformDependency,
    ConflictsWithArchitecture,
    InformationalInconclusive
}

public enum ArchitectureEvidenceBasis
{
    ConfirmedFact,
    PlatformConstraint,
    BenchmarkObservation,
    InformationalInconclusive
}

public sealed record ArchitectureAlignmentItem
{
    public string KnobKey { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string KnobName { get; init; } = string.Empty;

    // Explicit Fact vs Default vs Recommendation separation (TD-004 / TD-005)
    public string DetectedState { get; init; } = string.Empty;
    public string OsDefault { get; init; } = string.Empty;
    public string Recommendation { get; init; } = string.Empty;
    public ArchitectureEvidenceBasis EvidenceBasis { get; init; } = ArchitectureEvidenceBasis.ConfirmedFact;
    public string EvidenceBasisLabel { get; init; } = string.Empty;
    public string ApplicabilityConditions { get; init; } = string.Empty;
    public string TradeOffs { get; init; } = string.Empty;
    public Services.RegistryReadState? RegistryState { get; init; }
    public Services.SystemProbeStatus ProbeStatus { get; init; } = Services.SystemProbeStatus.Confirmed;

    // Backwards-compatible display aliases synchronized with DetectedState / OsDefault / Recommendation
    public string CurrentValue { get; init; } = string.Empty;
    public string OptimalTarget { get; init; } = string.Empty;
    public ArchitectureAlignmentVerdict Verdict { get; init; } = ArchitectureAlignmentVerdict.Aligned;
    public string VerdictLabel { get; init; } = string.Empty;
    public string Explanation { get; init; } = string.Empty;
    public bool IsLocked { get; init; }
    public string ActionHint { get; init; } = string.Empty;
}

public enum TimerMeasurementMethod
{
    HighResolutionWaitableTimer,
    ThreadSleepFallback,
    MixedFallback
}

public sealed record BenchmarkEnvironmentMetadata
{
    public string OsVersion { get; init; } = string.Empty;
    public string OsBuild { get; init; } = string.Empty;
    public string ProcessorArchitecture { get; init; } = string.Empty;
    public int LogicalCoreCount { get; init; }
    public SystemPowerSource PowerSource { get; init; } = SystemPowerSource.Unknown;
    public string PowerSourceLabel { get; init; } = string.Empty;
    public TimerMeasurementMethod TimerMeasurementMethod { get; init; } = TimerMeasurementMethod.HighResolutionWaitableTimer;
    public bool UsedTimerFallback { get; init; }
    public int QpcWarmupBatches { get; init; }
    public int QpcMeasuredBatches { get; init; }
    public int QpcCallsPerBatch { get; init; }
    public int TimerWarmupSamples { get; init; }
    public int TimerMeasuredSamples { get; init; }
    public int DispatchWarmupRounds { get; init; }
    public int DispatchMeasuredRounds { get; init; }
    public int DpcSampleCount { get; init; }
    public int AppCpuSampleCount { get; init; }
    public long TotalMeasurementDurationMs { get; init; }
}

public sealed record ArchitectureBenchmarkResult
{
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Label { get; init; } = "Baseline A";
    public SystemPowerSource PowerSource { get; init; } = SystemPowerSource.AcPower;
    public string PowerSourceLabel { get; init; } = "AC";

    // Metric 1: QPC Read Cost (ns/call) — warmed up, multi-iteration median / P95 / P99
    public double QpcMedianNs { get; init; }
    public double QpcP95Ns { get; init; }
    public double QpcP99Ns { get; init; }

    // Metric 2: Timer Wakeup Jitter (us) — explicit high-res vs Thread.Sleep fallback disclosure
    public double TimerResolutionMs { get; init; }
    public TimerMeasurementMethod TimerMeasurementMethod { get; init; } = TimerMeasurementMethod.HighResolutionWaitableTimer;
    public bool UsedTimerFallback { get; init; }
    public double TimerJitterMedianUs { get; init; }
    public double TimerJitterP95Us { get; init; }
    public double TimerJitterP99Us { get; init; }
    public double TimerJitterMaxUs { get; init; }

    // Metric 3: Foreground Thread Dispatch Latency (us) — warmed up, multi-iteration median / P95 / P99
    public double DispatchMedianUs { get; init; }
    public double DispatchP95Us { get; init; }
    public double DispatchP99Us { get; init; }

    // Metric 4: DPC & Interrupt Health (sampled observations; null when unavailable — NEVER fabricated 0.00%!)
    public bool HasCounterTelemetry { get; init; }
    public int DpcSampleCount { get; init; }
    public double? DpcTimePercent { get; init; }
    public double? DpcTimeMaxPercent { get; init; }
    public double? InterruptTimePercent { get; init; }
    public double? InterruptTimeMaxPercent { get; init; }
    public double? InterruptsPerSec { get; init; }

    // Metric 5: Application Process CPU Overhead (NOT global system idle CPU!)
    public double AppProcessCpuOverheadPercent { get; init; }
    public double AppProcessCpuMaxPercent { get; init; }
    public double IdleOverheadCpuPercent { get; init; }

    // Captured measurement environment & sample metadata
    public BenchmarkEnvironmentMetadata Environment { get; init; } = new();

    public double EffectiveAppProcessCpuOverheadPercent =>
        AppProcessCpuOverheadPercent > 0 ? AppProcessCpuOverheadPercent : IdleOverheadCpuPercent;
}

public enum AbBenchmarkVerdict
{
    Improved,
    WithinNoise,
    Regressed
}

public sealed record AbMetricDeltaRow
{
    public string MetricKey { get; init; } = string.Empty;
    public string MetricLabel { get; init; } = string.Empty;
    public string BaselineText { get; init; } = "-";
    public string CandidateText { get; init; } = "-";
    public string DeltaText { get; init; } = "-";
    public AbBenchmarkVerdict Verdict { get; init; } = AbBenchmarkVerdict.WithinNoise;
    public string VerdictBadge { get; init; } = string.Empty;
}

public sealed record ArchitectureAbComparison
{
    public ArchitectureBenchmarkResult BaselineA { get; init; } = new();
    public ArchitectureBenchmarkResult CandidateB { get; init; } = new();
    public AbBenchmarkVerdict OverallVerdict { get; init; } = AbBenchmarkVerdict.WithinNoise;
    public string VerdictLabel { get; init; } = string.Empty;
    public string SummaryText { get; init; } = string.Empty;
    public IReadOnlyList<AbMetricDeltaRow> Rows { get; init; } = Array.Empty<AbMetricDeltaRow>();
}

// =========================================================================
// Part 2: Customizable Alerts & Notifications Preferences
// =========================================================================

public enum AlertSeverityFilter
{
    All,
    ImportantAndCritical,
    CriticalOnly
}

public enum NotificationSoundMode
{
    SystemDefault,
    Silent
}

public enum NotificationCategory
{
    DriverUpdates,
    InstallAndRollback,
    StorageAndBatteryHealth,
    MemoryPressure,
    DriverStoreCleanup,
    ArchitectureAndBcd
}

public enum NotificationSeverity
{
    Info = 0,
    Important = 1,
    Critical = 2
}

/// <summary>
/// Mirrors Win32 QUERY_USER_NOTIFICATION_STATE from SHQueryUserNotificationState.
/// </summary>
public enum OsUserNotificationState
{
    Unknown = 0,
    NotPresent = 1,
    Busy = 2,
    RunningD3dFullScreen = 3,
    PresentationMode = 4,
    AcceptsNotifications = 5,
    QuietTime = 6,
    App = 7
}

public enum NotificationSuppressReason
{
    None,
    MasterDisabled,
    CategoryDisabled,
    SeverityFiltered,
    QuietHours,
    FullscreenOrGame
}

public enum NotificationDeliveryChannel
{
    None,
    WindowsToast,
    TrayBalloonFallback
}

public enum NotificationDeliveryOutcome
{
    Delivered,
    DeliveredViaFallback,
    SimulatedDryRun,
    Suppressed,
    Failed
}

public sealed record NotificationDispatchResult
{
    public NotificationDeliveryChannel Channel { get; init; } = NotificationDeliveryChannel.None;
    public NotificationDeliveryOutcome Outcome { get; init; } = NotificationDeliveryOutcome.Failed;
    public NotificationSuppressReason SuppressReason { get; init; } = NotificationSuppressReason.None;
    public string ErrorMessage { get; init; } = string.Empty;
    public string ToastXml { get; init; } = string.Empty;

    public bool IsDelivered =>
        Outcome is NotificationDeliveryOutcome.Delivered or NotificationDeliveryOutcome.DeliveredViaFallback;
}

public sealed record NotificationPreferences
{
    public bool NotificationsEnabled { get; init; } = true;
    public AlertSeverityFilter InAppAlertSeverity { get; init; } = AlertSeverityFilter.All;
    public NotificationSoundMode SoundMode { get; init; } = NotificationSoundMode.SystemDefault;

    // Per-Category Toggles
    public bool NotifyDriverUpdates { get; init; } = true;
    public bool NotifyInstallAndRollback { get; init; } = true;
    public bool NotifyStorageAndBatteryHealth { get; init; } = true;
    public bool NotifyMemoryPressure { get; init; } = true;
    public bool NotifyDriverStoreCleanup { get; init; } = true;
    public bool NotifyArchitectureAndBcd { get; init; } = true;

    // Customizable Numeric Thresholds
    public int SmartTempWarningCelsius { get; init; } = 65;        // 50..85
    public int SmartWearWarningPercent { get; init; } = 80;        // 50..95
    public int LowFreeRamWarningMb { get; init; } = 1024;          // 256..4096
    public int DriverStoreCleanupWarningMb { get; init; } = 1024;  // 256..10240

    // Quiet Hours & Fullscreen/Game Auto-Mute
    public bool QuietHoursEnabled { get; init; } = false;
    public string QuietHoursStart { get; init; } = "23:00";
    public string QuietHoursEnd { get; init; } = "08:00";
    public bool SuppressInFullscreenOrGames { get; init; } = true;

    public NotificationPreferences Normalize() => this with
    {
        SmartTempWarningCelsius = Math.Clamp(SmartTempWarningCelsius, 50, 85),
        SmartWearWarningPercent = Math.Clamp(SmartWearWarningPercent, 50, 95),
        LowFreeRamWarningMb = Math.Clamp(LowFreeRamWarningMb, 256, 4096),
        DriverStoreCleanupWarningMb = Math.Clamp(DriverStoreCleanupWarningMb, 256, 10240),
        QuietHoursStart = string.IsNullOrWhiteSpace(QuietHoursStart) ? "23:00" : QuietHoursStart.Trim(),
        QuietHoursEnd = string.IsNullOrWhiteSpace(QuietHoursEnd) ? "08:00" : QuietHoursEnd.Trim()
    };

    public bool IsCategoryEnabled(NotificationCategory category) => category switch
    {
        NotificationCategory.DriverUpdates => NotifyDriverUpdates,
        NotificationCategory.InstallAndRollback => NotifyInstallAndRollback,
        NotificationCategory.StorageAndBatteryHealth => NotifyStorageAndBatteryHealth,
        NotificationCategory.MemoryPressure => NotifyMemoryPressure,
        NotificationCategory.DriverStoreCleanup => NotifyDriverStoreCleanup,
        NotificationCategory.ArchitectureAndBcd => NotifyArchitectureAndBcd,
        _ => true
    };
}

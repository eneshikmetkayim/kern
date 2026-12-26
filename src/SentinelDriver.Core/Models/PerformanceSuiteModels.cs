namespace SentinelDriver.Core.Models;

public enum AdaptiveFrameRateMode
{
    Adaptive,
    Native,
    PowerSaver60
}

public sealed record AdaptiveFrameRateDecision
{
    public int TargetFps { get; init; } = 60;
    public int MonitorHz { get; init; } = 60;
    public int RenderTier { get; init; } = 2;
    public bool AnimationsEnabled { get; init; } = true;
    public bool OnBattery { get; init; }
    public bool BatterySaverActive { get; init; }
    public AdaptiveFrameRateMode Mode { get; init; } = AdaptiveFrameRateMode.Adaptive;
    public string RenderModeLabel { get; init; } = string.Empty;
}

public enum SystemFormFactor
{
    Unknown,
    Laptop,
    Desktop
}

public enum SystemPowerSource
{
    Unknown,
    AcPower,
    Battery,
    BatterySaver
}

public enum StorageMediaClass
{
    Unknown,
    NVMe,
    SataSsd,
    Hdd,
    Virtual
}

public enum GpuTopologyKind
{
    Unknown,
    Hybrid,
    Discrete,
    Integrated
}

public enum TweakRecommendationLevel
{
    Recommended,
    Neutral,
    NotRecommendedOnBattery,
    NotApplicableForHardware,
    Warning
}

public sealed record TweakRecommendation
{
    public string SettingKey { get; init; } = string.Empty;
    public TweakRecommendationLevel Level { get; init; } = TweakRecommendationLevel.Neutral;
    public string Reason { get; init; } = string.Empty;
}

public sealed record DynamicSystemProfile
{
    public SystemFormFactor FormFactor { get; init; } = SystemFormFactor.Unknown;
    public SystemPowerSource PowerSource { get; init; } = SystemPowerSource.Unknown;
    public string ActivePowerPlanName { get; init; } = string.Empty;
    public string ActivePowerPlanGuid { get; init; } = string.Empty;
    public Services.PowerPlanKind ActivePowerPlanKind { get; init; } = Services.PowerPlanKind.Unknown;
    public Services.SystemProbeStatus ActivePowerPlanProbeStatus { get; init; } = Services.SystemProbeStatus.Unavailable;
    public string CpuVendor { get; init; } = string.Empty;
    public string CpuName { get; init; } = string.Empty;
    public GpuTopologyKind GpuTopology { get; init; } = GpuTopologyKind.Unknown;
    public bool HasAmdGpu { get; init; }
    public bool HasNvidiaGpu { get; init; }
    public bool HasIntelGpu { get; init; }
    public double TotalRamGb { get; init; }
    public double AvailableRamGb { get; init; }
    public StorageMediaClass PrimaryStorageClass { get; init; } = StorageMediaClass.Unknown;
    public bool HasWslOrDocker { get; init; }
    public int MonitorHz { get; init; } = 60;
    public int RenderTier { get; init; } = 2;
    public string ProfileBadge { get; init; } = string.Empty;
    public string ContextSummary { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, TweakRecommendation> Recommendations { get; init; } =
        new Dictionary<string, TweakRecommendation>(StringComparer.OrdinalIgnoreCase);
}

public sealed record PerformanceSnapshot
{
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Label { get; init; } = string.Empty;
    public double TimerResolutionMs { get; init; }
    public double? TimerJitterMedianUs { get; init; }
    public double? TimerJitterP99Us { get; init; }
    public int MsiEnabledCount { get; init; }
    public int MsiEligibleCount { get; init; }
    public double TotalRamMb { get; init; }
    public double UsedRamMb { get; init; }
    public double StandbyRamMb { get; init; }
    public double ModifiedRamMb { get; init; }
    public double FreeRamMb { get; init; }
    public double DriverStoreTotalMb { get; init; }
    public int SupersededDriverCount { get; init; }
    public double SupersededDriverMb { get; init; }
    public int BcdAnomalyCount { get; init; }
}

public sealed record PerformanceDeltaRow
{
    public string MetricKey { get; init; } = string.Empty;
    public string MetricLabel { get; init; } = string.Empty;
    public string BeforeText { get; init; } = "-";
    public string AfterText { get; init; } = "-";
    public string DeltaText { get; init; } = "0";
    public bool IsImproved { get; init; }
    public bool IsNeutral { get; init; } = true;
}

public sealed record PerformanceComparisonReport
{
    public PerformanceSnapshot Before { get; init; } = new();
    public PerformanceSnapshot After { get; init; } = new();
    public bool IsPostRebootVerified { get; init; }
    public IReadOnlyList<PerformanceDeltaRow> Rows { get; init; } = Array.Empty<PerformanceDeltaRow>();
    public string SummaryText { get; init; } = string.Empty;
}

public sealed record BcdAuditFinding
{
    public string Key { get; init; } = string.Empty;
    public string RawValue { get; init; } = string.Empty;
    public string Severity { get; init; } = "Warning";
    public string Explanation { get; init; } = string.Empty;
}

public sealed record BcdAuditReport
{
    public bool Success { get; init; }
    public bool RequiresElevation { get; init; }
    public Services.SystemProbeStatus ProbeStatus { get; init; } = Services.SystemProbeStatus.Unavailable;
    public bool IsHealthyNativeTsc { get; init; }
    public string HypervisorLaunchType { get; init; } = "-";
    public string NxPolicy { get; init; } = "-";
    public string BootMenuPolicy { get; init; } = "-";
    public IReadOnlyList<BcdAuditFinding> Findings { get; init; } = Array.Empty<BcdAuditFinding>();
    public string SummaryText { get; init; } = string.Empty;
    public string RawOutput { get; init; } = string.Empty;
}

public sealed record MemoryStatusSnapshot
{
    public double TotalMb { get; init; }
    public double UsedMb { get; init; }
    public double StandbyMb { get; init; }
    public double ModifiedMb { get; init; }
    public double FreeMb { get; init; }
    public int MemoryLoadPercent { get; init; }
    public double StandbyPercent { get; init; }
    public string StandbyPercentText
    {
        get
        {
            var ci = System.Globalization.CultureInfo.CurrentCulture;
            return ci.TwoLetterISOLanguageName.Equals("tr", StringComparison.OrdinalIgnoreCase)
                ? $"%{StandbyPercent.ToString("F1", ci)}"
                : $"{StandbyPercent.ToString("F1", ci)}%";
        }
    }
    public bool ShouldRecommendPurge { get; init; }
    public string RecommendationText { get; init; } = string.Empty;
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.Now;
}

public sealed record SupersededDriverPackage
{
    public string PublishedInfName { get; init; } = string.Empty;
    public string OriginalInfName { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public string DeviceClass { get; init; } = string.Empty;
    public string OldVersion { get; init; } = string.Empty;
    public string NewerVersion { get; init; } = string.Empty;
    public string DriverStoreFolder { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public bool IsActiveOnDevice { get; init; }
    public bool IsProtectedCritical { get; init; }
    public string SizeText => FormatBytes(SizeBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

public sealed record DriverCleanupScanReport
{
    public string KernCachePath { get; init; } = string.Empty;
    public long KernCacheBytes { get; init; }
    public int KernCacheFileCount { get; init; }
    public long TotalDriverStoreBytes { get; init; }
    public IReadOnlyList<SupersededDriverPackage> SupersededPackages { get; init; } = Array.Empty<SupersededDriverPackage>();
    public long SupersededTotalBytes { get; init; }
    public int ActiveThirdPartyCount { get; init; }
    public string KernCacheSizeText => SupersededDriverPackage.FormatBytes(KernCacheBytes);
    public string TotalDriverStoreSizeText => SupersededDriverPackage.FormatBytes(TotalDriverStoreBytes);
    public string SupersededTotalSizeText => SupersededDriverPackage.FormatBytes(SupersededTotalBytes);
}

public sealed record DiskHealthInfo
{
    public int DeviceIndex { get; init; }
    public string FriendlyName { get; init; } = string.Empty;
    public StorageMediaClass MediaClass { get; init; } = StorageMediaClass.Unknown;
    public string BusTypeLabel { get; init; } = string.Empty;
    public double SizeGb { get; init; }
    public string HealthStatus { get; init; } = "Healthy";
    public string TelemetrySource { get; init; } = "CIM";
    public int? TemperatureC { get; init; }
    public int? TemperatureMaxC { get; init; }
    public int? WearPercent { get; init; }
    public int? RemainingLifePercent { get; init; }
    public int? AvailableSparePercent { get; init; }
    public int? AvailableSpareThresholdPercent { get; init; }
    public ulong? DataUnitsRead { get; init; }
    public ulong? DataUnitsWritten { get; init; }
    public double? TotalBytesReadTb { get; init; }
    public double? TotalBytesWrittenTb { get; init; }
    public ulong? PowerOnHours { get; init; }
    public ulong? PowerCycles { get; init; }
    public ulong? UnsafeShutdowns { get; init; }
    public ulong? MediaErrors { get; init; }
    public byte CriticalWarningFlags { get; init; }
    public bool IsWarning { get; init; }
    public string StatusBadge { get; init; } = string.Empty;
    public string WarningReason { get; init; } = string.Empty;
}

public sealed record BatteryHealthInfo
{
    public bool IsPresent { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public int ChargePercent { get; init; }
    public bool IsOnAcPower { get; init; }
    public uint? DesignCapacityMwh { get; init; }
    public uint? FullChargedCapacityMwh { get; init; }
    public double? HealthPercent { get; init; }
    public uint? CycleCount { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

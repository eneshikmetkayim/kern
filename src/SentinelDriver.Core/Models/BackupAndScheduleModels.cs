namespace SentinelDriver.Core.Models;

public sealed record RegistryChangeRecord
{
    public string Hive { get; init; } = "HKLM";
    public string SubKeyPath { get; init; } = string.Empty;
    public string ValueName { get; init; } = string.Empty;
    public bool Existed { get; init; }
    public string ValueKind { get; init; } = "DWord";
    public string? PreviousValue { get; init; }
    public string? NewValue { get; init; }
}

public enum BackupSnapshotType
{
    Driver,
    Registry
}

public sealed record BackupSnapshot
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public BackupSnapshotType Type { get; init; }
    public string Description { get; init; } = string.Empty;
    public string SnapshotPath { get; init; } = string.Empty;
    public string BackupDirectory { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public IReadOnlyList<string> ExportedOriginalInfs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PreInstallOemInfs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PostInstallOemInfs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedOemInfs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<RegistryChangeRecord> RegistryChanges { get; init; } = Array.Empty<RegistryChangeRecord>();
    public bool IsRolledBack { get; init; }
    public DateTimeOffset? RolledBackAt { get; init; }
}

public enum ScheduleInterval
{
    Disabled,
    OnLogon,
    Daily,
    Every3Days,
    Weekly
}

public sealed record ScheduleConfig
{
    public ScheduleInterval Interval { get; init; } = ScheduleInterval.Disabled;
    public string TimeOfDay { get; init; } = "10:00";
    public bool ShowNotifications { get; init; } = true;
    /// <summary>
    /// OFF by default so closing the window exits cleanly (0 MB RAM, 0% CPU idle footprint).
    /// Periodic checks run headless via Windows Task Scheduler.
    /// </summary>
    public bool MinimizeToTray { get; init; } = false;
    public bool IsTaskRegistered { get; init; }
    public string NextRunTime { get; init; } = string.Empty;
    public string LastRunTime { get; init; } = string.Empty;
}

public sealed record LastCheckSummary
{
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.Now;
    public int TotalDriversScanned { get; init; }
    public int UpdatesAvailableCount { get; init; }
    public int MissingDevicesCount { get; init; }
    public IReadOnlyList<string> UpdateTitles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MissingDeviceNames { get; init; } = Array.Empty<string>();
}

public sealed record SmokeTestReport
{
    public DateTimeOffset ExecutedAt { get; init; } = DateTimeOffset.Now;
    public long LocalScanElapsedMs { get; init; }
    public long RemoteScanElapsedMs { get; init; }
    public int ScanNodesUsed { get; init; }
    public SystemHardwareInfo SystemInfo { get; init; } = new();
    public int TotalInstalledDrivers { get; init; }
    public int DevicesNeedingRestart { get; init; }
    public int DevicesWithExtendedInfs { get; init; }
    public int MissingDevicesCount { get; init; }
    public IReadOnlyList<MissingDeviceItem> MissingDevices { get; init; } = Array.Empty<MissingDeviceItem>();
    public IReadOnlyList<DriverUpdateResult> CatalogSampleResults { get; init; } = Array.Empty<DriverUpdateResult>();
    public OemVendorResult OemResult { get; init; } = new();
    public int MsiTotalPciDevices { get; init; }
    public int MsiSafeCount { get; init; }
    public int MsiCautionCount { get; init; }
    public int MsiHighRiskLockedCount { get; init; }
    public IReadOnlyList<MsiDeviceEntry> MsiSampleDevices { get; init; } = Array.Empty<MsiDeviceEntry>();
    public InputLagSnapshot InputLag { get; init; } = new();
    public ScheduleConfig Schedule { get; init; } = new();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

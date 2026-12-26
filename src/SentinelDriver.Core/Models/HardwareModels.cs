namespace SentinelDriver.Core.Models;

public sealed record SystemHardwareInfo
{
    public string OsName { get; init; } = string.Empty;
    public string OsVersion { get; init; } = string.Empty;
    public string OsBuild { get; init; } = string.Empty;
    public string OsDisplayVersion { get; init; } = string.Empty;
    public string Architecture { get; init; } = "AMD64";
    public string SystemManufacturer { get; init; } = string.Empty;
    public string SystemModel { get; init; } = string.Empty;
    public string SystemFamily { get; init; } = string.Empty;
    public string SystemSku { get; init; } = string.Empty;
    public string BaseBoardManufacturer { get; init; } = string.Empty;
    public string BaseBoardProduct { get; init; } = string.Empty;
    public string BaseBoardVersion { get; init; } = string.Empty;
    public string BiosVendor { get; init; } = string.Empty;
    public string BiosVersion { get; init; } = string.Empty;
    public string BiosReleaseDate { get; init; } = string.Empty;
    public string CpuName { get; init; } = string.Empty;
    public string CpuVendor { get; init; } = string.Empty; // "AMD", "Intel", "Other"
    public IReadOnlyList<string> Gpus { get; init; } = Array.Empty<string>();
    public double TotalRamGb { get; init; }
    public bool IsElevated { get; init; }
    public DateTimeOffset CollectedAt { get; init; } = DateTimeOffset.Now;
}

public sealed record InstalledDriver
{
    public string DeviceName { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public string Manufacturer { get; init; } = string.Empty;
    public string DriverProviderName { get; init; } = string.Empty;
    public string DriverVersion { get; init; } = string.Empty;
    public DateTime? DriverDate { get; init; }
    public string InfName { get; init; } = string.Empty;
    public string MatchingDeviceId { get; init; } = string.Empty;
    public IReadOnlyList<string> HardwareIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CompatibleIds { get; init; } = Array.Empty<string>();
    public string DeviceClass { get; init; } = string.Empty;
    public string ClassGuid { get; init; } = string.Empty;
    public string DriverKey { get; init; } = string.Empty;
    public uint ConfigFlags { get; init; }
    public uint ProblemCode { get; init; }
    public uint DevNodeStatus { get; init; }
    public string PnPStatus { get; init; } = "OK";
    public bool NeedsRestart { get; init; }
    public IReadOnlyList<string> ExtendedInfs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ChildDevices { get; init; } = Array.Empty<string>();
    public string ParentInstanceId { get; init; } = string.Empty;
    public string ParentDeviceName { get; init; } = string.Empty;
    public bool IsInbox2006 { get; init; }
    public bool IsGenericSwComponent { get; init; }
    public string? CpuVendorMismatchWarning { get; init; }
    public string? OemSubsysVendorCode { get; init; }
    public bool IsSigned { get; init; } = true;
}

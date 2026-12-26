namespace SentinelDriver.Core.Models;

public sealed record OemDriverEntry
{
    public string Category { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string ReleaseDate { get; init; } = string.Empty;
    public string FileSize { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
    public bool IsBios { get; init; }
}

public sealed record GpuChipsetPortalLink
{
    public string Vendor { get; init; } = string.Empty;
    public string HardwareName { get; init; } = string.Empty;
    public string PortalTitle { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
}

public sealed record OemVendorResult
{
    public string VendorName { get; init; } = string.Empty;
    public string DetectedModel { get; init; } = string.Empty;
    public string SystemBoardId { get; init; } = string.Empty;
    public string SystemSku { get; init; } = string.Empty;
    public string CleanProductNumber { get; init; } = string.Empty;
    public string CurrentBiosVersion { get; init; } = string.Empty;
    public string CurrentBiosDate { get; init; } = string.Empty;
    public string SupportPortalUrl { get; init; } = string.Empty;
    public string BiosPortalUrl { get; init; } = string.Empty;
    public bool IsLiveApiResult { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public IReadOnlyList<OemDriverEntry> Drivers { get; init; } = Array.Empty<OemDriverEntry>();
    public IReadOnlyList<GpuChipsetPortalLink> GpuChipsetLinks { get; init; } = Array.Empty<GpuChipsetPortalLink>();
}

public enum MsiRiskLevel
{
    SafeRecommended,
    Caution,
    HighRiskLocked
}

public enum MsiDevicePriority
{
    Undefined = 0,
    Low = 1,
    Normal = 2,
    High = 3
}

public sealed record MsiDeviceEntry
{
    public string DeviceName { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public string VendorId { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public string SubsysId { get; init; } = string.Empty;
    public string ClassCode { get; init; } = string.Empty;
    public string DeviceCategory { get; init; } = string.Empty;
    public MsiRiskLevel RiskLevel { get; init; } = MsiRiskLevel.Caution;
    public string RiskReason { get; init; } = string.Empty;
    public bool MsiSupported { get; init; }
    public uint? MessageNumberLimit { get; init; }
    public MsiDevicePriority DevicePriority { get; init; } = MsiDevicePriority.Undefined;
    public bool OriginalMsiSupported { get; init; }
    public uint? OriginalMessageNumberLimit { get; init; }
    public MsiDevicePriority OriginalDevicePriority { get; init; } = MsiDevicePriority.Undefined;
    public string RegistryBasePath { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
}

public sealed record TimerResolutionInfo
{
    public double MinMs { get; init; }
    public double MaxMs { get; init; }
    public double CurrentMs { get; init; }
    public uint Min100Ns { get; init; }
    public uint Max100Ns { get; init; }
    public uint Current100Ns { get; init; }
    public bool IsSuccess { get; init; }
}

public sealed record InputLagSetting
{
    public string Key { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string CurrentValue { get; init; } = string.Empty;
    public string RecommendedValue { get; init; } = string.Empty;
    public bool IsOptimal { get; init; }
    public bool CanToggle { get; init; } = true;
    public string WarningText { get; init; } = string.Empty;
    public string RegistryHive { get; init; } = "HKLM";
    public string RegistryPath { get; init; } = string.Empty;
    public string ValueName { get; init; } = string.Empty;
    public Services.RegistryReadState RegistryState { get; init; } = Services.RegistryReadState.Missing;
    public string ReadErrorDetail { get; init; } = string.Empty;
    public bool IsStateConfirmed => RegistryState is Services.RegistryReadState.Present or Services.RegistryReadState.Missing;
}

public sealed record NetworkAdapterLatencyInfo
{
    public string Name { get; init; } = string.Empty;
    public string InterfaceDescription { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public bool HasNtRtf64Binding { get; init; }
    public bool NtRtf64Enabled { get; init; }
    public bool? RscIPv4Enabled { get; init; }
    public bool? RscIPv6Enabled { get; init; }
    public string FlowControl { get; init; } = "Bilinmiyor";
    public string InterruptModeration { get; init; } = "Bilinmiyor";
}

public sealed record PowerPlanInfo
{
    public string Guid { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsActive { get; init; }
    public string Usb3LinkPowerManagementAc { get; init; } = "Bilinmiyor";
}

public sealed record InputLagSnapshot
{
    public TimerResolutionInfo TimerResolution { get; init; } = new();
    public IReadOnlyList<InputLagSetting> Settings { get; init; } = Array.Empty<InputLagSetting>();
    public IReadOnlyList<NetworkAdapterLatencyInfo> NetworkAdapters { get; init; } = Array.Empty<NetworkAdapterLatencyInfo>();
    public IReadOnlyList<PowerPlanInfo> PowerPlans { get; init; } = Array.Empty<PowerPlanInfo>();
    public Services.SystemProbeStatus PowerPlansProbeStatus { get; init; } = Services.SystemProbeStatus.Unavailable;
    public string ActivePowerPlanGuid { get; init; } = string.Empty;
    public string ActiveUsb3LpmAc { get; init; } = "Bilinmiyor";
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.Now;
}

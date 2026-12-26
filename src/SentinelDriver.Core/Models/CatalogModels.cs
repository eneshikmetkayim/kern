namespace SentinelDriver.Core.Models;

public enum DriverHardwareCategory
{
    All,
    Graphics,
    Chipset,
    NetworkBluetooth,
    Audio,
    StorageSystem
}

public enum DriverComparisonStatus
{
    UpdateAvailable,
    UpToDate,
    InstalledNewer,
    AltBranch,
    NoMatch,
    Incompatible
}

public enum HwidMatchTier
{
    None,
    ExactSubsys,
    MatchingId,
    GenericVenDev,
    CompatibleId
}

public sealed record CatalogCandidate
{
    public string UpdateId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Products { get; init; } = string.Empty;
    public string Classification { get; init; } = string.Empty;
    public DateTime? LastUpdated { get; init; }
    public string Version { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Architecture { get; init; } = string.Empty;
    public string DriverClass { get; init; } = string.Empty;
    public string DriverManufacturer { get; init; } = string.Empty;
    public string DriverModel { get; init; } = string.Empty;
    public IReadOnlyList<string> HardwareIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DownloadUrls { get; init; } = Array.Empty<string>();
    public string PrimarySha1 { get; init; } = string.Empty;
    public bool IsExtensionPackage { get; init; }
    public string TargetWindowsVersion { get; init; } = string.Empty;
    public int WindowsVersionScore { get; init; }
    public HwidMatchTier MatchTier { get; init; }
    public string MatchedHardwareId { get; init; } = string.Empty;
    public bool IsOemSubsysMatch { get; init; }
    public string OemBadge { get; init; } = "Universal";
    public DriverComparisonStatus ComparisonStatus { get; init; } = DriverComparisonStatus.NoMatch;
    public string RejectionReason { get; init; } = string.Empty;
    public string SourceLabel { get; init; } = "Microsoft Catalog";
    public string DirectDownloadUrl { get; init; } = string.Empty;
    public string ReleaseNotesUrl { get; init; } = string.Empty;
    public string MarketingVersion { get; init; } = string.Empty;
    public bool IsWhql { get; init; } = true;
    public string CatalogDetailsUrl => !string.IsNullOrWhiteSpace(ReleaseNotesUrl)
        ? ReleaseNotesUrl
        : (!string.IsNullOrWhiteSpace(UpdateId) && Guid.TryParse(UpdateId, out _)
            ? $"https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid={UpdateId}"
            : DirectDownloadUrl);
}

public sealed record CabVerificationResult
{
    public bool IsVerified { get; init; }
    public string CabPath { get; init; } = string.Empty;
    public string ExtractedDirectory { get; init; } = string.Empty;
    public string ExpectedSha1 { get; init; } = string.Empty;
    public string ActualSha1 { get; init; } = string.Empty;
    public bool Sha1Matched { get; init; }
    public int CatFilesFound { get; init; }
    public bool AllSignaturesValid { get; init; }
    public IReadOnlyList<string> SignatureDetails { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllInfFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MatchedInfFiles { get; init; } = Array.Empty<string>();
    public string MatchedHardwareId { get; init; } = string.Empty;
    public string FailureReason { get; init; } = string.Empty;
}

public sealed record DriverUpdateResult
{
    public InstalledDriver Device { get; init; } = new();
    public IReadOnlyList<CatalogCandidate> Candidates { get; init; } = Array.Empty<CatalogCandidate>();
    public CatalogCandidate? BestCandidate { get; init; }
    public CatalogCandidate? AlternateBranchCandidate { get; init; }
    public DriverComparisonStatus Status { get; init; } = DriverComparisonStatus.NoMatch;
    public CabVerificationResult? Verification { get; init; }
    public string Notes { get; init; } = string.Empty;
    public IReadOnlyList<string> QueriesExecuted { get; init; } = Array.Empty<string>();
    public DriverHardwareCategory Category { get; init; } = DriverHardwareCategory.StorageSystem;
    public string SourceLabel { get; init; } = "Microsoft Catalog";
    public string InstalledMarketingVersion { get; init; } = string.Empty;
}

public sealed record DriverInstallResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public bool RebootRequired { get; init; }
    public bool AlreadyUpToDate { get; init; }
    public string BackupSnapshotPath { get; init; } = string.Empty;
    public IReadOnlyList<string> InstalledInfFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedOemInfs { get; init; } = Array.Empty<string>();
    public string OutputLog { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
}

public enum MissingDeviceReason
{
    ProblemDevice,
    UnknownDriverless,
    Inbox2006Driver,
    GenericSwComponent,
    CpuVendorMismatch
}

public enum MissingDeviceCategory
{
    ProblemDevice,
    CpuVendorMismatch,
    UnknownDriverless,
    Inbox2006Driver,
    MissingComponentInCatalog,
    ByDesignEmptySwComponent,
    OrphanedSwComponent
}

public sealed record MissingDeviceItem
{
    public string DeviceName { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public string Manufacturer { get; init; } = string.Empty;
    public string DeviceClass { get; init; } = string.Empty;
    public string InfName { get; init; } = string.Empty;
    public string DriverProvider { get; init; } = string.Empty;
    public string DriverVersion { get; init; } = string.Empty;
    public DateTime? DriverDate { get; init; }
    public uint ProblemCode { get; init; }
    public string ProblemDescription { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public MissingDeviceReason Reason { get; init; }
    public MissingDeviceCategory Category { get; init; } = MissingDeviceCategory.ProblemDevice;
    public string ReasonLabel { get; init; } = string.Empty;
    public IReadOnlyList<string> HardwareIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CompatibleIds { get; init; } = Array.Empty<string>();
    public string ParentInstanceId { get; init; } = string.Empty;
    public string ParentDeviceName { get; init; } = string.Empty;
    public string SuggestedAction { get; init; } = string.Empty;
    public string RemediationGuidance { get; init; } = string.Empty;
    public string? WarningNote { get; init; }
    public string? InfoNote { get; init; }
    public string CatalogCheckNote { get; init; } = string.Empty;
    public bool IsSearchableInCatalog { get; init; } = true;
    public bool IsHarmlessByDesign { get; init; }
    public bool IsCriticalClass { get; init; }
    public bool CanRestartDevice { get; init; }
    public bool CanBackupAndDisable { get; init; }
    public bool IsIgnored { get; init; }
}

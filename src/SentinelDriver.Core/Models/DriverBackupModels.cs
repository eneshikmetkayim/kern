namespace SentinelDriver.Core.Models;

public sealed record ThirdPartyDriverInfo
{
    public string PublishedInfName { get; init; } = string.Empty; // e.g., oem42.inf
    public string OriginalInfName { get; init; } = string.Empty;  // e.g., nv_dispi.inf
    public string DeviceName { get; init; } = string.Empty;
    public string DeviceClass { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public string DriverVersion { get; init; } = string.Empty;
    public DateTime? DriverDate { get; init; }
    public string SignerName { get; init; } = string.Empty;
    public string DriverStoreFolder { get; init; } = string.Empty;
    public long EstimatedSizeBytes { get; init; }
    public IReadOnlyList<string> InstanceIds { get; init; } = Array.Empty<string>();
}

public sealed record DriverBackupFileChecksum
{
    public string RelativePath { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Sha256 { get; init; } = string.Empty;
}

public sealed record DriverBackupManifestEntry
{
    public string PublishedInfName { get; init; } = string.Empty;
    public string OriginalInfName { get; init; } = string.Empty;
    public string Subfolder { get; init; } = string.Empty;
    public string InfRelativePath { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public string DriverVersion { get; init; } = string.Empty;
    public string DriverDate { get; init; } = string.Empty;
    public string DeviceClass { get; init; } = string.Empty;
    public string InfSha256 { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public IReadOnlyList<DriverBackupFileChecksum> PayloadFiles { get; init; } = Array.Empty<DriverBackupFileChecksum>();
}

public sealed record DriverBackupManifest
{
    public int SchemaVersion { get; init; } = 2;
    public string SnapshotId { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Label { get; init; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedUtc { get; init; }
    public bool IsComplete { get; init; } = true;
    public string MachineModel { get; init; } = string.Empty;
    public string BaseBoard { get; init; } = string.Empty;
    public string BiosVersion { get; init; } = string.Empty;
    public string OsBuild { get; init; } = string.Empty;
    public bool IsAutoBackup { get; init; }
    public int DriverCount { get; init; }
    public long TotalBytes { get; init; }
    public IReadOnlyList<DriverBackupManifestEntry> Entries { get; init; } = Array.Empty<DriverBackupManifestEntry>();
}

public enum BackupIntegrityFailureKind
{
    None,
    DirectoryMissing,
    IncompleteBackup,
    MissingManifest,
    MalformedManifest,
    EmptyManifest,
    PathTraversalDetected,
    MissingPayloadFile,
    SizeMismatch,
    HashMismatch,
    MissingChecksum,
    AccessDenied,
    IoError
}

public sealed record BackupIntegrityReport
{
    public bool IsValid { get; init; }
    public BackupIntegrityFailureKind PrimaryFailure { get; init; } = BackupIntegrityFailureKind.None;
    public DriverBackupManifest? Manifest { get; init; }
    public int VerifiedFiles { get; init; }
    public int MissingFiles { get; init; }
    public int SizeMismatchFiles { get; init; }
    public int HashMismatchFiles { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public string Summary => IsValid
        ? $"Backup integrity verified ({VerifiedFiles} file(s) matched expected sizes and SHA-256 hashes)."
        : $"Backup integrity validation failed ({PrimaryFailure}): {string.Join(" | ", Errors)}";
}

public sealed record DriverBackupSnapshotSummary
{
    public string SnapshotDirectory { get; init; } = string.Empty;
    public string ManifestPath { get; init; } = string.Empty;
    public DriverBackupManifest Manifest { get; init; } = new();
    public bool IsExternalImport { get; init; }
}

public enum DriverRestoreComparisonStatus
{
    SameVersion,
    DifferentVersionRestorable,
    MissingOnSystem
}

public sealed record DriverRestoreEntryDiff
{
    public DriverBackupManifestEntry Entry { get; init; } = new();
    public string InstalledVersion { get; init; } = "-";
    public DriverRestoreComparisonStatus Status { get; init; } = DriverRestoreComparisonStatus.MissingOnSystem;
}

public sealed record DriverBackupResult
{
    public bool Success { get; init; }
    public DriverBackupSnapshotSummary? Snapshot { get; init; }
    public int ExportedCount { get; init; }
    public int FailedCount { get; init; }
    public bool RestorePointCreated { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

public sealed record DriverRestoreResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public bool RebootRequired { get; init; }
    public BackupIntegrityFailureKind IntegrityFailure { get; init; } = BackupIntegrityFailureKind.None;
    public string Message { get; init; } = string.Empty;
}

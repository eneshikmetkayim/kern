namespace SentinelDriver.Core.Models;

public enum OperationJobKind
{
    DriverUpdate,
    VendorDownload,
    DriverBackup,
    DriverRestore,
    DryRunVerification
}

public enum OperationJobStage
{
    Queued,
    Downloading,
    Verifying,
    BackingUp,
    Extracting,
    Installing,
    Completed,
    RebootRequired,
    Failed,
    Cancelled
}

public enum ConsoleLogLevel
{
    Info,
    Download,
    Verify,
    Backup,
    Install,
    Success,
    Warning,
    Error
}

public sealed record ConsoleLogEntry
{
    public long SequenceId { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public ConsoleLogLevel Level { get; init; } = ConsoleLogLevel.Info;
    public string JobTag { get; init; } = "SYSTEM";
    public string Message { get; init; } = string.Empty;

    public string TimeText => Timestamp.ToString("HH:mm:ss.fff");

    public string LevelTag => Level switch
    {
        ConsoleLogLevel.Download => "DL",
        ConsoleLogLevel.Verify => "VERIFY",
        ConsoleLogLevel.Backup => "BACKUP",
        ConsoleLogLevel.Install => "INSTALL",
        ConsoleLogLevel.Success => "OK",
        ConsoleLogLevel.Warning => "WARN",
        ConsoleLogLevel.Error => "ERR",
        _ => "INFO"
    };
}

public sealed record OperationJobSnapshot
{
    public string JobId { get; init; } = Guid.NewGuid().ToString("N")[..10];
    public string Title { get; init; } = string.Empty;
    public string VendorBadge { get; init; } = string.Empty;
    public OperationJobKind Kind { get; init; }
    public OperationJobStage Stage { get; init; } = OperationJobStage.Queued;
    public double ProgressPercent { get; init; }
    public bool IsIndeterminate { get; init; }
    public long BytesReceived { get; init; }
    public long TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
    public double? EtaSeconds { get; init; }
    public int QueueOrder { get; init; }
    public string DetailText { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string OutputPath { get; init; } = string.Empty;
    public DateTimeOffset EnqueuedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? CompletedAt { get; init; }

    public bool IsTerminal => Stage is OperationJobStage.Completed or OperationJobStage.RebootRequired or OperationJobStage.Failed or OperationJobStage.Cancelled;
    public bool IsActive => Stage is OperationJobStage.Downloading or OperationJobStage.Verifying or OperationJobStage.BackingUp or OperationJobStage.Extracting or OperationJobStage.Installing;
    public bool CanCancel => !IsTerminal;
    public bool CanRetry => Stage is OperationJobStage.Failed or OperationJobStage.Cancelled;
}

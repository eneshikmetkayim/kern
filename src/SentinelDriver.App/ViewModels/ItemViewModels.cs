using CommunityToolkit.Mvvm.ComponentModel;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.ViewModels;

public partial class DriverUpdateRowViewModel : ObservableObject
{
    public DriverUpdateResult Result { get; }
    public int RowIndex { get; }

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>
    /// Completely decoupled from IsSelected: toggled ONLY by the dedicated expander chevron button,
    /// NEVER by clicking the selection CheckBox or quick action buttons.
    /// </summary>
    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _verificationBadge = string.Empty;

    [ObservableProperty]
    private string _installStatusMessage = string.Empty;

    public DriverUpdateRowViewModel(DriverUpdateResult result, int rowIndex = 0)
    {
        Result = result;
        RowIndex = rowIndex;
        _isSelected = result.Status == DriverComparisonStatus.UpdateAvailable && CanQueue;
    }

    public InstalledDriver Device => Result.Device;
    public CatalogCandidate? Best => Result.BestCandidate;
    public CatalogCandidate? AltBranch => Result.AlternateBranchCandidate;
    public DriverComparisonStatus Status => Result.Status;
    public DriverHardwareCategory Category => Result.Category;

    public string CheckBoxAutomationId => $"Chk_UpdateRow_{RowIndex}";
    public string ExpanderAutomationId => $"Btn_ExpandUpdateRow_{RowIndex}";
    public string QueueButtonAutomationId => $"Btn_QueueUpdateRow_{RowIndex}";
    public string CheckBoxAutomationName => $"{DeviceName} ({InstalledVersion})";

    public string DeviceName => Device.DeviceName;
    public string DeviceClass => Device.DeviceClass;
    public string InstalledVersion => !string.IsNullOrWhiteSpace(Result.InstalledMarketingVersion)
        ? Result.InstalledMarketingVersion
        : (string.IsNullOrWhiteSpace(Device.DriverVersion) ? "-" : Device.DriverVersion);
    public string InstalledDateText => Device.DriverDate?.ToString("yyyy-MM-dd") ?? "-";
    public string CandidateVersion => Best?.Version ?? "-";
    public string CandidateDateText => Best?.LastUpdated?.ToString("yyyy-MM-dd") ?? "-";
    public string CandidateSize => string.IsNullOrWhiteSpace(Best?.SizeText) ? "-" : Best.SizeText;
    public string OemBadge => Best?.OemBadge ?? "Universal";
    public string SourceBadge => !string.IsNullOrWhiteSpace(Result.SourceLabel) ? Result.SourceLabel : (Best?.SourceLabel ?? "Microsoft Catalog");
    public string CatalogUrl => Best?.CatalogDetailsUrl ?? string.Empty;
    public string DirectDownloadUrl => Best?.DirectDownloadUrl ?? string.Empty;
    public bool HasDirectDownload => !string.IsNullOrWhiteSpace(DirectDownloadUrl);
    public bool IsCatalogCabInstallable => Best != null && Guid.TryParse(Best.UpdateId, out _);

    /// <summary>
    /// Any row with a real downloadable Catalog .cab package OR an official direct vendor package URL can be selected &amp; queued.
    /// Info-only rows (no downloadable package) are clearly marked non-selectable.
    /// </summary>
    public bool CanQueue => IsCatalogCabInstallable || HasDirectDownload;
    public bool IsInfoOnly => !CanQueue;
    public bool CanInstall => IsCatalogCabInstallable && (Status == DriverComparisonStatus.UpdateAvailable || Status == DriverComparisonStatus.AltBranch);

    public string InfName => Device.InfName;
    public string ExtendedInfsText => Device.ExtendedInfs.Count > 0 ? string.Join(", ", Device.ExtendedInfs) : "-";
    public string HardwareIdSummary => Device.HardwareIds.FirstOrDefault() ?? Device.InstanceId;
    public string MatchDetails => Best != null && !string.IsNullOrWhiteSpace(Best.MatchedHardwareId)
        ? $"{Best.MatchTier} | {Best.MatchedHardwareId} — {Result.Notes}"
        : Result.Notes;
    public string AltBranchText => AltBranch != null ? $"{LocalizationService.Instance["Updates.StatusAltBranch"]}: {AltBranch.Version} ({AltBranch.LastUpdated:yyyy-MM-dd})" : string.Empty;

    public string StatusLabel => Status switch
    {
        DriverComparisonStatus.UpdateAvailable => LocalizationService.Instance["Updates.StatusAvailable"],
        DriverComparisonStatus.UpToDate => LocalizationService.Instance["Updates.StatusUpToDate"],
        DriverComparisonStatus.InstalledNewer => LocalizationService.Instance["Updates.StatusInstalledNewer"],
        DriverComparisonStatus.AltBranch => LocalizationService.Instance["Updates.StatusAltBranch"],
        DriverComparisonStatus.Incompatible => LocalizationService.Instance["Updates.StatusIncompatible"],
        _ => LocalizationService.Instance["Updates.StatusNoMatch"]
    };

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(AltBranchText));
    }
}

public partial class ThirdPartyDriverRowViewModel : ObservableObject
{
    public ThirdPartyDriverInfo Source { get; }

    [ObservableProperty]
    private bool _isSelected = true;

    public ThirdPartyDriverRowViewModel(ThirdPartyDriverInfo source)
    {
        Source = source;
    }

    public string PublishedInfName => Source.PublishedInfName;
    public string OriginalInfName => Source.OriginalInfName;
    public string DeviceName => Source.DeviceName;
    public string DeviceClass => Source.DeviceClass;
    public string ProviderName => string.IsNullOrWhiteSpace(Source.ProviderName) ? "-" : Source.ProviderName;
    public string DriverVersion => string.IsNullOrWhiteSpace(Source.DriverVersion) ? "-" : Source.DriverVersion;
    public string DateText => Source.DriverDate?.ToString("yyyy-MM-dd") ?? "-";
    public string SignerName => string.IsNullOrWhiteSpace(Source.SignerName) ? "-" : Source.SignerName;
    public string SizeText => Source.EstimatedSizeBytes > 0 ? DriverBackupService.FormatBytes(Source.EstimatedSizeBytes) : "-";
}

public partial class BackupSnapshotRowViewModel : ObservableObject
{
    public DriverBackupSnapshotSummary Source { get; }

    public BackupSnapshotRowViewModel(DriverBackupSnapshotSummary source)
    {
        Source = source;
    }

    public string SnapshotId => Source.Manifest.SnapshotId;
    public string Label => string.IsNullOrWhiteSpace(Source.Manifest.Label) ? SnapshotId : Source.Manifest.Label;
    public string CreatedText => Source.Manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public int DriverCount => Source.Manifest.DriverCount;
    public string SizeText => DriverBackupService.FormatBytes(Source.Manifest.TotalBytes);
    public string MachineSummary => string.IsNullOrWhiteSpace(Source.Manifest.MachineModel)
        ? Source.SnapshotDirectory
        : $"{Source.Manifest.MachineModel} · BIOS {Source.Manifest.BiosVersion} · Build {Source.Manifest.OsBuild}";
    public bool IsAutoBackup => Source.Manifest.IsAutoBackup;
    public bool IsExternalImport => Source.IsExternalImport;
    public string SnapshotDirectory => Source.SnapshotDirectory;
}

public partial class RestoreEntryRowViewModel : ObservableObject
{
    public DriverRestoreEntryDiff Source { get; }

    [ObservableProperty]
    private bool _isSelected;

    public RestoreEntryRowViewModel(DriverRestoreEntryDiff source)
    {
        Source = source;
        _isSelected = source.Status != DriverRestoreComparisonStatus.SameVersion;
    }

    public DriverBackupManifestEntry Entry => Source.Entry;
    public string DeviceName => Entry.DeviceName;
    public string ProviderName => string.IsNullOrWhiteSpace(Entry.ProviderName) ? "-" : Entry.ProviderName;
    public string PublishedInfName => Entry.PublishedInfName;
    public string OriginalInfName => Entry.OriginalInfName;
    public string BackupVersion => string.IsNullOrWhiteSpace(Entry.DriverVersion) ? "-" : Entry.DriverVersion;
    public string InstalledVersion => Source.InstalledVersion;
    public string SizeText => DriverBackupService.FormatBytes(Entry.SizeBytes);
    public DriverRestoreComparisonStatus Status => Source.Status;

    public string StatusLabel => Status switch
    {
        DriverRestoreComparisonStatus.SameVersion => LocalizationService.Instance["Backup.DiffSame"],
        DriverRestoreComparisonStatus.DifferentVersionRestorable => LocalizationService.Instance["Backup.DiffDifferent"],
        _ => LocalizationService.Instance["Backup.DiffMissing"]
    };

    public void RefreshLocalizedLabels() => OnPropertyChanged(nameof(StatusLabel));
}

public partial class OperationJobRowViewModel : ObservableObject
{
    public string JobId { get; }

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _vendorBadge = string.Empty;
    [ObservableProperty] private OperationJobKind _kind;
    [ObservableProperty] private OperationJobStage _stage;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private string _detailText = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _outputPath = string.Empty;
    [ObservableProperty] private int _queueOrder;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isTerminal;

    public OperationJobRowViewModel(OperationJobSnapshot snap)
    {
        JobId = snap.JobId;
        UpdateFrom(snap);
    }

    public bool HasOutputPath => !string.IsNullOrWhiteSpace(OutputPath);

    public string StageLabel => Stage switch
    {
        OperationJobStage.Queued => LocalizationService.Instance["Console.StageQueued"],
        OperationJobStage.Downloading => LocalizationService.Instance["Console.StageDownloading"],
        OperationJobStage.Verifying => LocalizationService.Instance["Console.StageVerifying"],
        OperationJobStage.BackingUp => LocalizationService.Instance["Console.StageBackingUp"],
        OperationJobStage.Extracting => LocalizationService.Instance["Console.StageExtracting"],
        OperationJobStage.Installing => LocalizationService.Instance["Console.StageInstalling"],
        OperationJobStage.Completed => LocalizationService.Instance["Console.StageCompleted"],
        OperationJobStage.RebootRequired => LocalizationService.Instance["Console.StageReboot"],
        OperationJobStage.Failed => LocalizationService.Instance["Console.StageFailed"],
        OperationJobStage.Cancelled => LocalizationService.Instance["Console.StageCancelled"],
        _ => Stage.ToString()
    };

    public void UpdateFrom(OperationJobSnapshot snap)
    {
        Title = snap.Title;
        VendorBadge = snap.VendorBadge;
        Kind = snap.Kind;
        Stage = snap.Stage;
        ProgressPercent = snap.ProgressPercent;
        IsIndeterminate = snap.IsIndeterminate && snap.IsActive;
        DetailText = snap.DetailText;
        ErrorMessage = snap.ErrorMessage;
        OutputPath = snap.OutputPath;
        QueueOrder = snap.QueueOrder;
        CanCancel = snap.CanCancel;
        CanRetry = snap.CanRetry;
        IsActive = snap.IsActive;
        IsTerminal = snap.IsTerminal;
        OnPropertyChanged(nameof(StageLabel));
        OnPropertyChanged(nameof(HasOutputPath));
    }

    public void RefreshLocalizedLabels() => OnPropertyChanged(nameof(StageLabel));
}

public sealed class ConsoleLogRowViewModel
{
    public ConsoleLogEntry Entry { get; }
    public ConsoleLogRowViewModel(ConsoleLogEntry entry) => Entry = entry;

    public long SequenceId => Entry.SequenceId;
    public string TimeText => Entry.TimeText;
    public string LevelTag => Entry.LevelTag;
    public string JobTag => Entry.JobTag;
    public string Message => Entry.Message;
    public ConsoleLogLevel Level => Entry.Level;
}

public partial class MsiDeviceRowViewModel : ObservableObject
{
    public MsiDeviceEntry Source { get; }

    [ObservableProperty]
    private bool _msiSupported;

    [ObservableProperty]
    private MsiDevicePriority _devicePriority;

    [ObservableProperty]
    private bool _isUnlocked;

    public MsiDeviceRowViewModel(MsiDeviceEntry source)
    {
        Source = source;
        _msiSupported = source.MsiSupported;
        _devicePriority = source.DevicePriority;
        _isUnlocked = source.RiskLevel != MsiRiskLevel.HighRiskLocked;
    }

    public string DeviceName => Source.DeviceName;
    public string InstanceId => Source.InstanceId;
    public string Category => Source.DeviceCategory;
    public MsiRiskLevel RiskLevel => Source.RiskLevel;
    public string RiskReason => Source.RiskReason;
    public string VenDevText => $"VEN_{Source.VendorId} / DEV_{Source.DeviceId} (CC_{Source.ClassCode})";
    public string LimitText => Source.MessageNumberLimit.HasValue ? Source.MessageNumberLimit.Value.ToString() : "-";

    public string RiskBadge => RiskLevel switch
    {
        MsiRiskLevel.SafeRecommended => LocalizationService.Instance["Tuning.RiskSafe"],
        MsiRiskLevel.Caution => LocalizationService.Instance["Tuning.RiskCaution"],
        MsiRiskLevel.HighRiskLocked => LocalizationService.Instance["Tuning.RiskLocked"],
        _ => "-"
    };

    public string BeginnerTooltip => Source.RiskReason;

    public bool IsDirty => MsiSupported != Source.OriginalMsiSupported || DevicePriority != Source.OriginalDevicePriority;

    public MsiDeviceEntry ToUpdatedEntry() => Source with
    {
        MsiSupported = MsiSupported,
        DevicePriority = DevicePriority
    };
}

public partial class WizardRecommendationRowViewModel : ObservableObject
{
    public WizardSafeRecommendation Source { get; }

    [ObservableProperty]
    private bool _isSelected;

    public WizardRecommendationRowViewModel(WizardSafeRecommendation source)
    {
        Source = source;
        _isSelected = source.IsSelectedByDefault;
    }

    public string Id => Source.Id;
    public string DeviceName => Source.DeviceName;
    public string FriendlyExplanation => Source.FriendlyExplanation;
    public string CurrentVersion => Source.CurrentVersion;
    public string TargetVersion => Source.TargetVersion;
    public string CategoryBadge => Source.CategoryBadge;
    public bool IsUpdateCandidate => Source.IsUpdateCandidate;
}

public partial class WizardPerformanceOptionRowViewModel : ObservableObject
{
    public WizardPerformanceOption Source { get; }

    [ObservableProperty]
    private bool _isSelected;

    public WizardPerformanceOptionRowViewModel(WizardPerformanceOption source)
    {
        Source = source;
        _isSelected = source.IsEnabled && !source.IsLinkOnly && source.IsSelectedByDefault;
    }

    public string Id => Source.Id;
    public WizardPerformanceOptionKind Kind => Source.Kind;
    public string Title => Source.Title;
    public string Description => Source.Description;
    public string CurrentStateText => Source.CurrentStateText;
    public string ApplicabilityBadge => Source.ApplicabilityBadge;
    public bool IsRecommended => Source.IsRecommended;
    public bool IsEnabled => Source.IsEnabled;
    public bool RequiresElevation => Source.RequiresElevation;
    public bool RequiresReboot => Source.RequiresReboot;
    public string DisabledOrCautionReason => Source.DisabledOrCautionReason;
    public bool IsLinkOnly => Source.IsLinkOnly;
    public bool ShowCheckBox => !Source.IsLinkOnly;
}

public sealed record NamedOption(string Key, string Label);

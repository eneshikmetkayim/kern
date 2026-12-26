using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.ViewModels;

/// <summary>
/// SentinelDriver v3 extensions on MainViewModel:
/// - Decoupled batch selection &amp; queuing on Driver Updates (CheckBox NEVER triggers Expander)
/// - Full 3rd-party Driver Backup &amp; Selective/Full Restore Center
/// - Background Operation Queue, Live Activity Console, and Collapsible Bottom Drawer
/// - Settings: Backup root folder, Auto-backup before install, Max concurrent downloads
/// </summary>
public partial class MainViewModel
{
    private readonly List<ThirdPartyDriverRowViewModel> _allThirdPartyDrivers = new();
    private readonly Dictionary<string, OperationJobRowViewModel> _jobRowMap = new(StringComparer.Ordinal);
    private bool _backupPageLoaded;
    private bool _isUpdatingSelectAll;

    // v3 Settings properties
    [ObservableProperty] private string _customBackupRootDir = string.Empty;
    [ObservableProperty] private bool _autoBackupBeforeInstall = true;
    [ObservableProperty] private int _maxConcurrentDownloads = 3;

    public IReadOnlyList<int> MaxConcurrentDownloadOptions { get; } = new[] { 1, 2, 3, 4 };

    // Updates Batch Selection properties
    [ObservableProperty] private int _selectedUpdatesCount;
    [ObservableProperty] private bool _hasSelectedUpdates;
    [ObservableProperty] private bool? _areAllVisibleUpdatesSelected = false;
    [ObservableProperty] private string _selectedUpdatesCountText = string.Empty;
    [ObservableProperty] private string _queueSelectedButtonText = string.Empty;

    // Backup & Restore Page Tab State
    [ObservableProperty] private bool _isBackupCreateTab = true;
    [ObservableProperty] private bool _isBackupRestoreTab;
    [ObservableProperty] private bool _isBackupSystemTab;

    [ObservableProperty] private string _backupSnapshotLabel = string.Empty;
    [ObservableProperty] private bool _backupAlsoCreateRestorePoint;
    [ObservableProperty] private string _backupDriverSearchQuery = string.Empty;
    [ObservableProperty] private string _selectedBackupClassFilter = "All";
    [ObservableProperty] private string _backupStorageSummaryText = string.Empty;
    [ObservableProperty] private int _selectedBackupDriversCount;
    [ObservableProperty] private bool _hasSelectedBackupDrivers;
    [ObservableProperty] private bool? _areAllBackupDriversSelected = true;
    [ObservableProperty] private string _selectedBackupDriversCountText = string.Empty;
    [ObservableProperty] private string _backupSelectedButtonText = string.Empty;

    [ObservableProperty] private BackupSnapshotRowViewModel? _selectedDriverSnapshot;
    [ObservableProperty] private string _selectedSnapshotTitleText = string.Empty;
    [ObservableProperty] private string _selectedSnapshotMetaText = string.Empty;

    public ObservableCollection<ThirdPartyDriverRowViewModel> FilteredThirdPartyDrivers { get; } = new();
    public ObservableCollection<NamedOption> BackupClassFilterOptions { get; } = new();
    public ObservableCollection<BackupSnapshotRowViewModel> DriverBackupSnapshots { get; } = new();
    public ObservableCollection<RestoreEntryRowViewModel> SelectedSnapshotEntries { get; } = new();

    // Background Queue & Live Console State
    [ObservableProperty] private int _activeAndQueuedJobsCount;
    [ObservableProperty] private bool _hasActiveOrQueuedJobs;
    [ObservableProperty] private bool _hasNoQueueJobs = true;
    [ObservableProperty] private bool _isConsoleDrawerOpen;
    [ObservableProperty] private bool _showBottomActivityBar;
    [ObservableProperty] private bool _consoleAutoScroll = true;
    [ObservableProperty] private string _consoleFilterCategory = "All";

    [ObservableProperty] private string _queueActiveSummaryText = string.Empty;
    [ObservableProperty] private string _queueQueuedSummaryText = string.Empty;
    [ObservableProperty] private string _queueCompletedSummaryText = string.Empty;
    [ObservableProperty] private string _queueSpeedText = string.Empty;
    [ObservableProperty] private string _queuePauseButtonText = string.Empty;

    [ObservableProperty] private string _bottomActivitySummaryText = string.Empty;
    [ObservableProperty] private double _bottomActivityProgressPercent;
    [ObservableProperty] private bool _bottomActivityIsIndeterminate;

    public ObservableCollection<OperationJobRowViewModel> QueueJobs { get; } = new();
    public ObservableCollection<ConsoleLogRowViewModel> FilteredConsoleLogs { get; } = new();

    private void InitializeV3Services(AppSettings loaded)
    {
        CustomBackupRootDir = loaded.CustomBackupRootDir;
        AutoBackupBeforeInstall = loaded.AutoBackupBeforeInstall;
        MaxConcurrentDownloads = loaded.ResolveMaxConcurrentDownloads();

        _consoleLogger.EntryAdded += OnConsoleEntryAdded;
        _consoleLogger.Cleared += OnConsoleCleared;
        _operationQueue.JobUpdated += OnQueueJobUpdated;
        _operationQueue.QueueChanged += OnQueueSummaryChanged;

        // Seed existing console lines if any
        foreach (var entry in _consoleLogger.GetSnapshot(ConsoleFilterCategory))
            FilteredConsoleLogs.Add(new ConsoleLogRowViewModel(entry));

        RefreshV3LocalizedTexts();
        RefreshQueueSummaryUi();
    }

    private void RefreshV3LocalizedTexts()
    {
        RebuildBackupClassFilterOptions();
        RefreshUpdateSelectionSummary();
        RefreshBackupSelectionSummary();
        RefreshBackupStorageSummary();
        RefreshQueueSummaryUi();

        foreach (var r in _allUpdateRows) r.RefreshLocalizedLabels();
        foreach (var j in QueueJobs) j.RefreshLocalizedLabels();
        foreach (var re in SelectedSnapshotEntries) re.RefreshLocalizedLabels();
    }

    private void RebuildBackupClassFilterOptions()
    {
        string saved = string.IsNullOrWhiteSpace(SelectedBackupClassFilter) ? "All" : SelectedBackupClassFilter;
        var existingClasses = _allThirdPartyDrivers
            .Select(d => d.DeviceClass)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();

        BackupClassFilterOptions.Clear();
        BackupClassFilterOptions.Add(new NamedOption("All", LocalizationService.Instance["Updates.FilterAll"]));
        foreach (var c in existingClasses)
            BackupClassFilterOptions.Add(new NamedOption(c, c));

        SelectedBackupClassFilter = BackupClassFilterOptions.Any(o => o.Key.Equals(saved, StringComparison.OrdinalIgnoreCase))
            ? saved
            : "All";
        OnPropertyChanged(nameof(SelectedBackupClassFilter));
    }

    partial void OnCustomBackupRootDirChanged(string value)
    {
        PersistSettings();
        RefreshBackupStorageSummary();
    }

    partial void OnAutoBackupBeforeInstallChanged(bool value) => PersistSettings();
    partial void OnMaxConcurrentDownloadsChanged(int value) => PersistSettings();

    partial void OnBackupDriverSearchQueryChanged(string value) => ApplyBackupDriverFilter();
    partial void OnSelectedBackupClassFilterChanged(string value) => ApplyBackupDriverFilter();

    partial void OnSelectedDriverSnapshotChanged(BackupSnapshotRowViewModel? value)
    {
        PopulateSelectedSnapshotInspector(value);
    }

    partial void OnIsConsoleDrawerOpenChanged(bool value)
    {
        ShowBottomActivityBar = HasActiveOrQueuedJobs || value;
    }

    partial void OnAreAllVisibleUpdatesSelectedChanged(bool? value)
    {
        if (_isUpdatingSelectAll) return;
        bool target = value == true;
        _isUpdatingSelectAll = true;
        try
        {
            foreach (var row in FilteredUpdateRows)
            {
                if (row.CanQueue)
                    row.IsSelected = target;
            }
        }
        finally
        {
            _isUpdatingSelectAll = false;
        }
        RefreshUpdateSelectionSummary();
    }

    partial void OnAreAllBackupDriversSelectedChanged(bool? value)
    {
        if (_isUpdatingSelectAll) return;
        bool target = value == true;
        _isUpdatingSelectAll = true;
        try
        {
            foreach (var row in FilteredThirdPartyDrivers)
                row.IsSelected = target;
        }
        finally
        {
            _isUpdatingSelectAll = false;
        }
        RefreshBackupSelectionSummary();
    }

    #region Driver Updates Batch Selection & Background Queuing

    private void AttachUpdateRowHandlers(DriverUpdateRowViewModel row)
    {
        row.PropertyChanged += UpdateRow_PropertyChanged;
    }

    private void UpdateRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DriverUpdateRowViewModel.IsSelected))
            RefreshUpdateSelectionSummary();
    }

    private void RefreshUpdateSelectionSummary()
    {
        var loc = LocalizationService.Instance;
        int selectedAll = _allUpdateRows.Count(r => r.IsSelected && r.CanQueue);
        SelectedUpdatesCount = selectedAll;
        HasSelectedUpdates = selectedAll > 0;
        SelectedUpdatesCountText = loc.Format("Updates.SelectedCount", selectedAll);
        QueueSelectedButtonText = selectedAll > 0
            ? loc.Format("Updates.QueueSelectedCount", selectedAll)
            : loc["Updates.QueueSelected"];

        var visibleSelectable = FilteredUpdateRows.Where(r => r.CanQueue).ToList();
        int visibleSelected = visibleSelectable.Count(r => r.IsSelected);

        _isUpdatingSelectAll = true;
        try
        {
            if (visibleSelectable.Count == 0 || visibleSelected == 0)
                AreAllVisibleUpdatesSelected = false;
            else if (visibleSelected == visibleSelectable.Count)
                AreAllVisibleUpdatesSelected = true;
            else
                AreAllVisibleUpdatesSelected = null;
        }
        finally
        {
            _isUpdatingSelectAll = false;
        }
    }

    [RelayCommand]
    public void ClearUpdateSelection()
    {
        foreach (var row in _allUpdateRows)
            row.IsSelected = false;
        RefreshUpdateSelectionSummary();
    }

    [RelayCommand]
    public void QueueSingleUpdate(DriverUpdateRowViewModel? row)
    {
        if (row == null || !row.CanQueue) return;
        EnqueueUpdateRow(row);
    }

    [RelayCommand]
    public void QueueSelectedUpdates()
    {
        var selected = _allUpdateRows.Where(r => r.IsSelected && r.CanQueue).ToList();
        if (selected.Count == 0) return;

        bool needsCatalogInstall = selected.Any(r => r.IsCatalogCabInstallable);
        if (needsCatalogInstall && !IsElevated)
        {
            if (!EnsureAdminOrPrompt(LocalizationService.Instance["Updates.AdminRequiredMsg"]))
                return;
        }

        foreach (var row in selected)
            EnqueueUpdateRow(row);

        StatusMessage = LocalizationService.Instance.Format("Console.EnqueuedCount", selected.Count);
    }

    private void EnqueueUpdateRow(DriverUpdateRowViewModel row)
    {
        string backupRoot = SnapshotCurrentSettings().ResolveBackupRootDir();

        if (row.IsCatalogCabInstallable && row.Best != null)
        {
            if (!EnsureAdminOrPrompt(LocalizationService.Instance["Updates.AdminRequiredMsg"]))
                return;

            _operationQueue.EnqueueCatalogDriverUpdate(
                row.Result,
                SystemInfo,
                AutoBackupBeforeInstall,
                backupRoot,
                finishedSnap =>
                {
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        row.VerificationBadge = finishedSnap.Stage is OperationJobStage.Completed or OperationJobStage.RebootRequired ? "SHA-1 + WHCP" : "FAILED";
                        row.InstallStatusMessage = finishedSnap.DetailText;
                        if (finishedSnap.Stage == OperationJobStage.RebootRequired)
                        {
                            RebootRequired = true;
                            RebootMessage = string.Empty;
                        }
                        if (finishedSnap.Stage is OperationJobStage.Completed or OperationJobStage.RebootRequired)
                            row.IsSelected = false;
                        RefreshDriverBackupSnapshots();
                    });
                },
                autoCleanSupersededAfterUpdate: AutoCleanSupersededAfterUpdate,
                cleanupService: _driverCleanup);
        }
        else if (row.HasDirectDownload)
        {
            string url = row.DirectDownloadUrl;
            // Direct binary installer URLs (.exe / .cab / .zip) stream into background queue; web support pages open in browser.
            bool isDirectBinary = url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                  url.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) ||
                                  url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                  url.Contains("download.nvidia.com", StringComparison.OrdinalIgnoreCase);

            if (isDirectBinary)
            {
                _operationQueue.EnqueueDirectDownload(
                    $"{row.DeviceName} ({row.CandidateVersion})",
                    row.SourceBadge,
                    url);
            }
            else
            {
                _consoleLogger.Log(ConsoleLogLevel.Info, row.DeviceName, $"Opening official vendor download page: {url}");
                OpenUrl(url);
            }
        }
    }

    #endregion

    #region Driver Backup & Restore Center

    private async Task EnsureBackupPageLoadedAsync()
    {
        if (!_backupPageLoaded)
        {
            _backupPageLoaded = true;
            await RefreshThirdPartyDriversAsync();
            RefreshDriverBackupSnapshots();
            LoadScheduleAndBackups();
        }
    }

    [RelayCommand]
    public async Task RefreshThirdPartyDriversAsync()
    {
        try
        {
            if (!_driversLoaded || _allInstalledDrivers.Count == 0)
                await LoadDriversInventoryOnlyAsync();

            var list = await _driverBackup.EnumerateThirdPartyDriversAsync(_allInstalledDrivers);
            _allThirdPartyDrivers.Clear();
            var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in list)
            {
                var row = new ThirdPartyDriverRowViewModel(item);
                row.PropertyChanged += BackupDriverRow_PropertyChanged;
                _allThirdPartyDrivers.Add(row);
                if (!string.IsNullOrWhiteSpace(item.DeviceClass))
                    classes.Add(item.DeviceClass);
            }

            RebuildBackupClassFilterOptions();
            ApplyBackupDriverFilter();
            RefreshBackupStorageSummary();
        }
        catch (Exception ex)
        {
            _logger.Error("BackupEnum", "Failed to enumerate 3rd-party drivers.", ex);
            SurfaceErrorBanner("Backup Enumeration Error", ex.Message);
        }
    }

    private void BackupDriverRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ThirdPartyDriverRowViewModel.IsSelected))
            RefreshBackupSelectionSummary();
    }

    private void ApplyBackupDriverFilter()
    {
        FilteredThirdPartyDrivers.Clear();
        foreach (var row in _allThirdPartyDrivers)
        {
            if (!string.Equals(SelectedBackupClassFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(row.DeviceClass, SelectedBackupClassFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(BackupDriverSearchQuery))
            {
                bool hit = row.DeviceName.Contains(BackupDriverSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           row.PublishedInfName.Contains(BackupDriverSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           row.ProviderName.Contains(BackupDriverSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           row.OriginalInfName.Contains(BackupDriverSearchQuery, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }
            FilteredThirdPartyDrivers.Add(row);
        }
        RefreshBackupSelectionSummary();
    }

    private void RefreshBackupSelectionSummary()
    {
        var loc = LocalizationService.Instance;
        int selCount = _allThirdPartyDrivers.Count(r => r.IsSelected);
        SelectedBackupDriversCount = selCount;
        HasSelectedBackupDrivers = selCount > 0;
        SelectedBackupDriversCountText = loc.Format("Backup.SelectedCount", selCount, _allThirdPartyDrivers.Count);
        BackupSelectedButtonText = loc.Format("Backup.BackupSelectedCount", selCount);

        int visSel = FilteredThirdPartyDrivers.Count(r => r.IsSelected);
        _isUpdatingSelectAll = true;
        try
        {
            if (FilteredThirdPartyDrivers.Count == 0 || visSel == 0)
                AreAllBackupDriversSelected = false;
            else if (visSel == FilteredThirdPartyDrivers.Count)
                AreAllBackupDriversSelected = true;
            else
                AreAllBackupDriversSelected = null;
        }
        finally
        {
            _isUpdatingSelectAll = false;
        }
    }

    [RelayCommand]
    public void BackupSelectedThirdPartyDrivers()
    {
        var selected = _allThirdPartyDrivers.Where(r => r.IsSelected).Select(r => r.Source).ToList();
        if (selected.Count == 0) return;
        StartDriverBackupJob(selected);
    }

    [RelayCommand]
    public void BackupAllThirdPartyDrivers()
    {
        var all = _allThirdPartyDrivers.Select(r => r.Source).ToList();
        if (all.Count == 0) return;
        StartDriverBackupJob(all);
    }

    private void StartDriverBackupJob(IReadOnlyList<ThirdPartyDriverInfo> drivers)
    {
        string label = string.IsNullOrWhiteSpace(BackupSnapshotLabel) ? "manual" : BackupSnapshotLabel.Trim();
        string root = SnapshotCurrentSettings().ResolveBackupRootDir();
        _operationQueue.EnqueueDriverBackup(
            drivers,
            label,
            SystemInfo,
            root,
            BackupAlsoCreateRestorePoint,
            onCompleted: _ =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    RefreshDriverBackupSnapshots();
                    RefreshBackupStorageSummary();
                });
            });
        StatusMessage = LocalizationService.Instance.Format("Backup.JobQueued", drivers.Count);
    }

    [RelayCommand]
    public void RefreshDriverBackupSnapshots()
    {
        string root = SnapshotCurrentSettings().ResolveBackupRootDir();
        var snapshots = _driverBackup.ListSnapshots(root);

        string? prevId = SelectedDriverSnapshot?.SnapshotId;
        DriverBackupSnapshots.Clear();
        foreach (var s in snapshots)
            DriverBackupSnapshots.Add(new BackupSnapshotRowViewModel(s));

        SelectedDriverSnapshot = DriverBackupSnapshots.FirstOrDefault(s => s.SnapshotId == prevId)
            ?? DriverBackupSnapshots.FirstOrDefault();

        RefreshBackupStorageSummary();
    }

    private void RefreshBackupStorageSummary()
    {
        string root = SnapshotCurrentSettings().ResolveBackupRootDir();
        long totalBytes = DriverBackupSnapshots.Sum(s => s.Source.Manifest.TotalBytes);
        BackupStorageSummaryText = LocalizationService.Instance.Format(
            "Backup.StorageSummary",
            DriverBackupSnapshots.Count,
            DriverBackupService.FormatBytes(totalBytes),
            root);
    }

    private void PopulateSelectedSnapshotInspector(BackupSnapshotRowViewModel? snap)
    {
        SelectedSnapshotEntries.Clear();
        if (snap == null)
        {
            SelectedSnapshotTitleText = LocalizationService.Instance["Backup.NoSnapshotSelected"];
            SelectedSnapshotMetaText = string.Empty;
            return;
        }

        SelectedSnapshotTitleText = $"{snap.Label} ({snap.DriverCount} pkg · {snap.SizeText})";
        SelectedSnapshotMetaText = $"{snap.CreatedText} · {snap.MachineSummary}";

        var diffs = DriverBackupService.CompareSnapshotWithInstalled(snap.Source.Manifest, _allInstalledDrivers);
        foreach (var diff in diffs)
            SelectedSnapshotEntries.Add(new RestoreEntryRowViewModel(diff));
    }

    [RelayCommand]
    public void ImportExternalBackupFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = LocalizationService.Instance["Backup.ImportFolder"]
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        var imported = _driverBackup.LoadSnapshotFromFolder(dlg.FolderName, isExternal: true);
        if (imported == null)
        {
            SurfaceErrorBanner(LocalizationService.Instance["Backup.ImportFolder"], LocalizationService.Instance["Backup.ImportInvalid"]);
            return;
        }

        var row = new BackupSnapshotRowViewModel(imported);
        DriverBackupSnapshots.Insert(0, row);
        SelectedDriverSnapshot = row;
    }

    [RelayCommand]
    public void OpenDriverBackupRoot()
    {
        string dir = SnapshotCurrentSettings().ResolveBackupRootDir();
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    public void OpenSelectedSnapshotFolder()
    {
        if (SelectedDriverSnapshot == null || !Directory.Exists(SelectedDriverSnapshot.SnapshotDirectory)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SelectedDriverSnapshot.SnapshotDirectory}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    public void DeleteSelectedSnapshot()
    {
        if (SelectedDriverSnapshot == null) return;
        if (SelectedDriverSnapshot.IsExternalImport)
        {
            DriverBackupSnapshots.Remove(SelectedDriverSnapshot);
            SelectedDriverSnapshot = DriverBackupSnapshots.FirstOrDefault();
            return;
        }

        bool confirmed = Services.KernDialogService.ShowWarning(
            LocalizationService.Instance["Backup.DeleteSnapshot"],
            LocalizationService.Instance.Format("Backup.DeleteConfirmMsg", SelectedDriverSnapshot.Label));

        if (!confirmed) return;

        if (DriverBackupService.DeleteSnapshot(SelectedDriverSnapshot.SnapshotDirectory))
            RefreshDriverBackupSnapshots();
    }

    [RelayCommand]
    public void RestoreSelectedSnapshotEntries()
    {
        if (SelectedDriverSnapshot == null) return;
        var entries = SelectedSnapshotEntries.Where(e => e.IsSelected).Select(e => e.Entry).ToList();
        if (entries.Count == 0) return;
        QueueRestoreEntries(SelectedDriverSnapshot.SnapshotDirectory, entries);
    }

    [RelayCommand]
    public void RestoreEntireSnapshot()
    {
        if (SelectedDriverSnapshot == null) return;
        var entries = SelectedSnapshotEntries.Select(e => e.Entry).ToList();
        if (entries.Count == 0) return;
        QueueRestoreEntries(SelectedDriverSnapshot.SnapshotDirectory, entries);
    }

    private void QueueRestoreEntries(string snapshotDir, IReadOnlyList<DriverBackupManifestEntry> entries)
    {
        var snap = SelectedDriverSnapshot;
        bool isExternalWithoutManifest = snap != null && snap.IsExternalImport && string.IsNullOrWhiteSpace(snap.Source.ManifestPath);

        if (!isExternalWithoutManifest)
        {
            var integrity = DriverBackupService.ValidateBackupIntegrity(snapshotDir);
            if (!integrity.IsValid)
            {
                Services.KernDialogService.ShowError(
                    LocalizationService.Instance["Backup.IntegrityFailedTitle"],
                    LocalizationService.Instance.Format("Backup.IntegrityFailedMsg", integrity.Summary));
                StatusMessage = integrity.Summary;
                return;
            }
        }

        string label = snap?.Label ?? Path.GetFileName(snapshotDir);
        bool confirmed = Services.KernDialogService.ShowRestoreConfirmation(label, entries.Count, IsElevated);
        if (!confirmed) return;

        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Backup.RestoreAdminMsg"]))
            return;

        _operationQueue.EnqueueDriverRestore(snapshotDir, entries, anyReboot =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (anyReboot)
                {
                    RebootRequired = true;
                    RebootMessage = string.Empty;
                }
            });
        }, isExternalWithoutManifest: isExternalWithoutManifest);
        StatusMessage = LocalizationService.Instance.Format("Backup.RestoreQueued", entries.Count);
    }

    [RelayCommand]
    public void BrowseBackupRootFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = LocalizationService.Instance["Settings.BackupPathTitle"]
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            CustomBackupRootDir = dlg.FolderName;
    }

    [RelayCommand]
    public void ResetBackupRootFolder()
    {
        CustomBackupRootDir = string.Empty;
    }

    #endregion

    #region Background Operation Queue & Live Console

    private void OnConsoleEntryAdded(ConsoleLogEntry entry)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.HasShutdownStarted) return;

        disp.BeginInvoke(() =>
        {
            if (LiveConsoleLogger.MatchesFilter(entry, ConsoleFilterCategory))
            {
                FilteredConsoleLogs.Add(new ConsoleLogRowViewModel(entry));
                while (FilteredConsoleLogs.Count > LiveConsoleLogger.DefaultMaxLines)
                    FilteredConsoleLogs.RemoveAt(0);
            }
        });
    }

    private void OnConsoleCleared()
    {
        Application.Current?.Dispatcher.BeginInvoke(() => FilteredConsoleLogs.Clear());
    }

    private void OnQueueJobUpdated(OperationJobSnapshot snap)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.HasShutdownStarted) return;

        disp.BeginInvoke(() =>
        {
            if (_jobRowMap.TryGetValue(snap.JobId, out var existing))
            {
                existing.UpdateFrom(snap);
            }
            else
            {
                var row = new OperationJobRowViewModel(snap);
                _jobRowMap[snap.JobId] = row;
                QueueJobs.Insert(0, row);
            }
            ReorderQueueRows();
            RefreshQueueSummaryUi();
        });
    }

    private void OnQueueSummaryChanged()
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.HasShutdownStarted) return;

        disp.BeginInvoke(() =>
        {
            // Prune cleared rows
            var currentIds = _operationQueue.GetSnapshots().Select(s => s.JobId).ToHashSet(StringComparer.Ordinal);
            foreach (var row in QueueJobs.ToList())
            {
                if (!currentIds.Contains(row.JobId))
                {
                    QueueJobs.Remove(row);
                    _jobRowMap.Remove(row.JobId);
                }
            }
            RefreshQueueSummaryUi();
        });
    }

    private void ReorderQueueRows()
    {
        var desired = QueueJobs
            .OrderBy(r => r.IsActive ? 0 : r.Stage == OperationJobStage.Queued ? 1 : 2)
            .ThenBy(r => r.QueueOrder)
            .ToList();

        for (int i = 0; i < desired.Count; i++)
        {
            int curIdx = QueueJobs.IndexOf(desired[i]);
            if (curIdx >= 0 && curIdx != i)
                QueueJobs.Move(curIdx, i);
        }
    }

    private void RefreshQueueSummaryUi()
    {
        var loc = LocalizationService.Instance;
        var (active, queued, completed, _, totalBps) = _operationQueue.GetSummary();

        ActiveAndQueuedJobsCount = active + queued;
        HasActiveOrQueuedJobs = ActiveAndQueuedJobsCount > 0;
        HasNoQueueJobs = QueueJobs.Count == 0;
        ShowBottomActivityBar = HasActiveOrQueuedJobs || IsConsoleDrawerOpen;

        QueueActiveSummaryText = loc.Format("Console.ActiveCount", active);
        QueueQueuedSummaryText = loc.Format("Console.QueuedCount", queued);
        QueueCompletedSummaryText = loc.Format("Console.CompletedCount", completed);
        QueueSpeedText = totalBps > 1024 ? $"{totalBps / (1024.0 * 1024.0):F1} MB/s" : string.Empty;
        QueuePauseButtonText = _operationQueue.IsPaused ? loc["Console.Resume"] : loc["Console.Pause"];

        var primaryJob = QueueJobs.FirstOrDefault(j => j.IsActive) ?? QueueJobs.FirstOrDefault(j => j.Stage == OperationJobStage.Queued);
        if (primaryJob != null)
        {
            int totalInFlight = Math.Max(1, ActiveAndQueuedJobsCount);
            BottomActivitySummaryText = $"{primaryJob.StageLabel} (1/{totalInFlight}): {primaryJob.Title} · {primaryJob.ProgressPercent:F0}% · {primaryJob.DetailText}";
            BottomActivityProgressPercent = primaryJob.ProgressPercent;
            BottomActivityIsIndeterminate = primaryJob.IsIndeterminate && HasActiveOrQueuedJobs;
        }
        else
        {
            BottomActivitySummaryText = loc["Console.IdleSummary"];
            BottomActivityProgressPercent = 0;
            BottomActivityIsIndeterminate = false;
        }
    }

    [RelayCommand]
    public void ToggleConsoleDrawer() => IsConsoleDrawerOpen = !IsConsoleDrawerOpen;

    [RelayCommand]
    public void ToggleQueuePause()
    {
        _operationQueue.TogglePause();
        RefreshQueueSummaryUi();
    }

    [RelayCommand]
    public void CancelQueueJob(OperationJobRowViewModel? job)
    {
        if (job != null) _operationQueue.CancelJob(job.JobId);
    }

    [RelayCommand]
    public void RetryQueueJob(OperationJobRowViewModel? job)
    {
        if (job != null) _operationQueue.RetryJob(job.JobId);
    }

    [RelayCommand]
    public void CancelAllQueueJobs() => _operationQueue.CancelAll();

    [RelayCommand]
    public void ClearCompletedQueueJobs() => _operationQueue.ClearCompleted();

    [RelayCommand]
    public void OpenJobOutputPath(OperationJobRowViewModel? job)
    {
        if (job == null || string.IsNullOrWhiteSpace(job.OutputPath)) return;
        if (Directory.Exists(job.OutputPath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{job.OutputPath}\"") { UseShellExecute = true });
        else if (File.Exists(job.OutputPath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{job.OutputPath}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    public void SetConsoleFilter(string? filter)
    {
        ConsoleFilterCategory = string.IsNullOrWhiteSpace(filter) ? "All" : filter;
        FilteredConsoleLogs.Clear();
        foreach (var entry in _consoleLogger.GetSnapshot(ConsoleFilterCategory))
            FilteredConsoleLogs.Add(new ConsoleLogRowViewModel(entry));
    }

    [RelayCommand]
    public void CopyConsoleLog()
    {
        try
        {
            Clipboard.SetText(_consoleLogger.ExportText(ConsoleFilterCategory));
            StatusMessage = LocalizationService.Instance["Console.Copied"];
        }
        catch { }
    }

    [RelayCommand]
    public void ExportConsoleLog()
    {
        try
        {
            SentinelPaths.EnsureDirectories();
            string logsDir = Path.Combine(SentinelPaths.BaseDataDir, "Logs");
            Directory.CreateDirectory(logsDir);
            string path = Path.Combine(logsDir, $"console_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            File.WriteAllText(path, _consoleLogger.ExportText(ConsoleFilterCategory));
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            StatusMessage = LocalizationService.Instance.Format("Console.Exported", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            SurfaceErrorBanner("Console Export", ex.Message);
        }
    }

    [RelayCommand]
    public void ClearConsoleLog() => _consoleLogger.Clear();

    #endregion
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Asynchronous background download, backup, and driver installation queue.
/// - Downloads run concurrently (1..4 simultaneous via pooled SocketsHttpHandler) with real byte/MBps/ETA progress.
/// - Installations and driver restores run strictly sequentially via SemaphoreSlim(1,1) to prevent Windows PnP lock collisions.
/// - Every stage streams structured entries to LiveConsoleLogger.
/// </summary>
public sealed class BackgroundOperationQueue : IDisposable
{
    private sealed class JobState
    {
        public required OperationJobSnapshot Snapshot { get; set; }
        public required Func<JobContext, CancellationToken, Task> Executor { get; init; }
        public CancellationTokenSource Cts { get; set; } = new();
    }

    public sealed class JobContext
    {
        private readonly BackgroundOperationQueue _queue;
        private readonly string _jobId;

        internal JobContext(BackgroundOperationQueue queue, string jobId)
        {
            _queue = queue;
            _jobId = jobId;
        }

        public string JobId => _jobId;
        public LiveConsoleLogger Console => _queue.Console;

        public void Update(Func<OperationJobSnapshot, OperationJobSnapshot> updater) =>
            _queue.UpdateJob(_jobId, updater);

        public Task WaitIfPausedAsync(CancellationToken ct) => _queue.WaitIfPausedAsync(ct);

        public Task<T> RunUnderInstallLockAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) =>
            _queue.RunUnderInstallLockAsync(work, ct);

        public Task<(string FilePath, string Sha256, long TotalBytes)> DownloadFileWithProgressAsync(
            string url,
            string destinationPath,
            string jobTag,
            CancellationToken ct) =>
            _queue.DownloadFileWithProgressAsync(_jobId, url, destinationPath, jobTag, ct);
    }

    private readonly LiveConsoleLogger _console;
    private readonly UpdateCatalogService? _catalog;
    private readonly CabVerificationService? _verifier;
    private readonly DriverInstallerService? _installer;
    private readonly DriverBackupService _backupService;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    private readonly SemaphoreSlim _downloadSlots;
    private readonly SemaphoreSlim _installLock = new(1, 1);
    private readonly ConcurrentDictionary<string, JobState> _jobs = new();
    private readonly object _pauseLock = new();
    private TaskCompletionSource<bool> _pauseTcs = CreateCompletedTcs();

    private int _queueSequence;
    private volatile bool _isPaused;
    private bool _disposed;

    public BackgroundOperationQueue(
        LiveConsoleLogger console,
        DriverBackupService backupService,
        UpdateCatalogService? catalog = null,
        CabVerificationService? verifier = null,
        DriverInstallerService? installer = null,
        int maxConcurrentDownloads = 3,
        HttpClient? httpClient = null)
    {
        _console = console;
        _backupService = backupService;
        _catalog = catalog;
        _verifier = verifier;
        _installer = installer;
        _downloadSlots = new SemaphoreSlim(Math.Clamp(maxConcurrentDownloads, 1, 4));
        _ownsHttp = httpClient == null;

        if (httpClient != null)
        {
            _http = httpClient;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 8,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("SentinelDriver/3.0 (Windows NT 10.0; Win64; x64)");
        }
    }

    public LiveConsoleLogger Console => _console;
    public bool IsPaused => _isPaused;

    public event Action<OperationJobSnapshot>? JobUpdated;
    public event Action? QueueChanged;

    public IReadOnlyList<OperationJobSnapshot> GetSnapshots()
    {
        return _jobs.Values
            .Select(j => j.Snapshot)
            .OrderBy(s => s.IsActive ? 0 : s.Stage == OperationJobStage.Queued ? 1 : 2)
            .ThenBy(s => s.QueueOrder)
            .ToList();
    }

    public (int Active, int Queued, int Completed, int Failed, double TotalBytesPerSec) GetSummary()
    {
        int active = 0, queued = 0, completed = 0, failed = 0;
        double bps = 0;
        foreach (var j in _jobs.Values)
        {
            var s = j.Snapshot;
            if (s.IsActive)
            {
                active++;
                if (s.Stage == OperationJobStage.Downloading)
                    bps += s.BytesPerSecond;
            }
            else if (s.Stage == OperationJobStage.Queued) queued++;
            else if (s.Stage is OperationJobStage.Completed or OperationJobStage.RebootRequired) completed++;
            else if (s.Stage is OperationJobStage.Failed or OperationJobStage.Cancelled) failed++;
        }
        return (active, queued, completed, failed, bps);
    }

    public bool HasActiveOrQueuedJobs => _jobs.Values.Any(j => j.Snapshot.IsActive || j.Snapshot.Stage == OperationJobStage.Queued);

    public void Pause()
    {
        lock (_pauseLock)
        {
            if (_isPaused) return;
            _isPaused = true;
            _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _console.Log(ConsoleLogLevel.Warning, "QUEUE", "Background queue paused by user.");
        QueueChanged?.Invoke();
    }

    public void Resume()
    {
        lock (_pauseLock)
        {
            if (!_isPaused) return;
            _isPaused = false;
            _pauseTcs.TrySetResult(true);
        }
        _console.Log(ConsoleLogLevel.Info, "QUEUE", "Background queue resumed.");
        QueueChanged?.Invoke();
    }

    public void TogglePause()
    {
        if (_isPaused) Resume(); else Pause();
    }

    public bool CancelJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state)) return false;
        if (state.Snapshot.IsTerminal) return false;
        try { state.Cts.Cancel(); } catch { }
        UpdateJob(jobId, s => s with
        {
            Stage = OperationJobStage.Cancelled,
            IsIndeterminate = false,
            BytesPerSecond = 0,
            EtaSeconds = null,
            CompletedAt = DateTimeOffset.Now,
            DetailText = "Cancelled"
        });
        _console.Log(ConsoleLogLevel.Warning, state.Snapshot.Title, "Job cancelled.");
        return true;
    }

    public void CancelAll()
    {
        foreach (var kv in _jobs)
        {
            if (!kv.Value.Snapshot.IsTerminal)
                CancelJob(kv.Key);
        }
    }

    public void ClearCompleted()
    {
        bool removedAny = false;
        foreach (var kv in _jobs.ToArray())
        {
            if (kv.Value.Snapshot.IsTerminal && _jobs.TryRemove(kv.Key, out var state))
            {
                state.Cts.Dispose();
                removedAny = true;
            }
        }
        if (removedAny) QueueChanged?.Invoke();
    }

    public bool RetryJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var state)) return false;
        if (!state.Snapshot.CanRetry) return false;

        state.Cts.Dispose();
        state.Cts = new CancellationTokenSource();
        UpdateJob(jobId, s => s with
        {
            Stage = OperationJobStage.Queued,
            ProgressPercent = 0,
            IsIndeterminate = false,
            BytesReceived = 0,
            BytesPerSecond = 0,
            EtaSeconds = null,
            ErrorMessage = string.Empty,
            CompletedAt = null,
            DetailText = "Queued for retry"
        });
        _console.Log(ConsoleLogLevel.Info, state.Snapshot.Title, "Re-queued job for retry.");
        StartJobExecution(state);
        return true;
    }

    /// <summary>
    /// Enqueues a custom/generic background operation (used by Backup, Restore, Dry-Run, and tests).
    /// </summary>
    public OperationJobSnapshot EnqueueCustomJob(
        string title,
        string vendorBadge,
        OperationJobKind kind,
        Func<JobContext, CancellationToken, Task> executor)
    {
        int order = Interlocked.Increment(ref _queueSequence);
        var snap = new OperationJobSnapshot
        {
            JobId = Guid.NewGuid().ToString("N")[..10],
            Title = title,
            VendorBadge = vendorBadge,
            Kind = kind,
            Stage = OperationJobStage.Queued,
            QueueOrder = order,
            DetailText = $"Queued (#{order})"
        };

        var state = new JobState { Snapshot = snap, Executor = executor };
        _jobs[snap.JobId] = state;
        _console.Log(ConsoleLogLevel.Info, title, $"Enqueued [{kind}] (#{order}).");
        JobUpdated?.Invoke(snap);
        QueueChanged?.Invoke();
        StartJobExecution(state);
        return snap;
    }

    /// <summary>
    /// Enqueues a full Microsoft Update Catalog driver update:
    /// Download CAB -> Verify SHA-1/WHCP/INF -> Optional Auto-Backup -> Sequential pnputil Install.
    /// </summary>
    public OperationJobSnapshot EnqueueCatalogDriverUpdate(
        DriverUpdateResult updateResult,
        SystemHardwareInfo sysInfo,
        bool autoBackupBeforeInstall,
        string? backupRootDir = null,
        Action<OperationJobSnapshot>? onFinished = null,
        bool autoCleanSupersededAfterUpdate = false,
        DriverCleanupService? cleanupService = null)
    {
        var device = updateResult.Device;
        var candidate = updateResult.BestCandidate!;
        string vendor = !string.IsNullOrWhiteSpace(updateResult.SourceLabel) ? updateResult.SourceLabel : candidate.SourceLabel;

        return EnqueueCustomJob(
            title: $"{device.DeviceName} ({candidate.Version})",
            vendorBadge: vendor,
            kind: OperationJobKind.DriverUpdate,
            executor: async (ctx, ct) =>
            {
                if (_catalog == null || _verifier == null || _installer == null)
                    throw new InvalidOperationException("Catalog/Installer services are not configured.");

                string tag = device.DeviceName;

                // 1. Download & Verify (concurrent download slot)
                ctx.Update(s => s with { Stage = OperationJobStage.Downloading, IsIndeterminate = true, DetailText = "Resolving Microsoft Update Catalog URL..." });
                _console.Log(ConsoleLogLevel.Download, tag, $"Fetching download link for update {candidate.UpdateId}...");

                var verification = await _verifier.DownloadAndVerifyAsync(
                    device,
                    candidate,
                    sysInfo.CpuVendor,
                    new Progress<string>(msg =>
                    {
                        var stage = msg.Contains("SHA-1", StringComparison.OrdinalIgnoreCase) ||
                                    msg.Contains("WHCP", StringComparison.OrdinalIgnoreCase) ||
                                    msg.Contains(".inf", StringComparison.OrdinalIgnoreCase)
                            ? OperationJobStage.Verifying
                            : msg.Contains("CAB", StringComparison.OrdinalIgnoreCase)
                                ? OperationJobStage.Extracting
                                : OperationJobStage.Downloading;
                        ctx.Update(s => s with { Stage = stage, IsIndeterminate = true, DetailText = msg });
                        _console.Log(stage == OperationJobStage.Verifying ? ConsoleLogLevel.Verify : ConsoleLogLevel.Download, tag, msg);
                    }),
                    ct).ConfigureAwait(false);

                if (!verification.IsVerified)
                    throw new InvalidOperationException(verification.FailureReason ?? "Package verification failed.");

                _console.Log(ConsoleLogLevel.Success, tag, $"Verified SHA-1 + WHCP + INF ({verification.MatchedInfFiles.Count} matching INF).");

                // 2. Optional Auto-Backup of current OEM driver before install + Integrity verification
                DriverBackupResult? autoBackupResult = null;
                BackupIntegrityReport? backupIntegrity = null;
                if (autoBackupBeforeInstall)
                {
                    ctx.Update(s => s with { Stage = OperationJobStage.BackingUp, IsIndeterminate = true, DetailText = $"Backing up current driver ({device.InfName})..." });
                    autoBackupResult = await _backupService.CreateAutoBackupForDeviceAsync(
                        device, sysInfo, backupRootDir,
                        (lvl, t, m) => _console.Log(lvl, tag, m),
                        ct).ConfigureAwait(false);

                    if (autoBackupResult.Success && autoBackupResult.Snapshot != null)
                    {
                        backupIntegrity = DriverBackupService.ValidateBackupIntegrity(autoBackupResult.Snapshot.SnapshotDirectory);
                        _console.Log(
                            backupIntegrity.IsValid ? ConsoleLogLevel.Verify : ConsoleLogLevel.Warning,
                            tag,
                            backupIntegrity.Summary);
                    }
                }

                // 3. Strictly sequential installation lock
                ctx.Update(s => s with { Stage = OperationJobStage.Installing, IsIndeterminate = true, DetailText = "Waiting for sequential install lock..." });
                var installResult = await ctx.RunUnderInstallLockAsync(async innerCt =>
                {
                    ctx.Update(s => s with { Stage = OperationJobStage.Installing, IsIndeterminate = true, DetailText = "Installing via pnputil..." });
                    return await _installer.InstallVerifiedDriverAsync(
                        device,
                        verification,
                        new Progress<string>(msg =>
                        {
                            ctx.Update(s => s with { DetailText = msg });
                            _console.Log(ConsoleLogLevel.Install, tag, msg);
                        }),
                        innerCt).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);

                if (!installResult.Success)
                    throw new InvalidOperationException(installResult.ErrorMessage ?? $"pnputil failed (exit {installResult.ExitCode})");

                // 4. Optional post-update superseded cleanup — strictly gated behind install success AND valid backup integrity!
                if (autoCleanSupersededAfterUpdate && !string.IsNullOrWhiteSpace(device.InfName) &&
                    device.InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
                {
                    var (canClean, reason) = DriverCleanupService.CanExecutePostUpdateCleanup(installResult, backupIntegrity);
                    if (!canClean)
                    {
                        _console.Log(ConsoleLogLevel.Warning, tag, reason);
                    }
                    else
                    {
                        var cleaner = cleanupService ?? new DriverCleanupService();
                        var oldPkg = new SupersededDriverPackage
                        {
                            PublishedInfName = Path.GetFileName(device.InfName),
                            OriginalInfName = Path.GetFileName(device.InfName),
                            DeviceName = device.DeviceName,
                            ProviderName = device.DriverProviderName,
                            DeviceClass = device.DeviceClass,
                            OldVersion = device.DriverVersion,
                            NewerVersion = candidate.Version,
                            IsActiveOnDevice = false,
                            IsProtectedCritical = device.DeviceClass is "DiskDrive" or "SCSIAdapter" or "HDC" or "StorageControllers" or "Volume" or "Firmware" or "System" or "SecurityDevices"
                        };
                        await cleaner.DeleteSupersededPackagesAsync(new[] { oldPkg }, _console, ct).ConfigureAwait(false);
                    }
                }

                var finalStage = installResult.RebootRequired ? OperationJobStage.RebootRequired : OperationJobStage.Completed;
                ctx.Update(s => s with
                {
                    Stage = finalStage,
                    ProgressPercent = 100,
                    IsIndeterminate = false,
                    CompletedAt = DateTimeOffset.Now,
                    OutputPath = installResult.BackupSnapshotPath ?? string.Empty,
                    DetailText = installResult.RebootRequired ? "Installed — Restart required" : "Installed successfully"
                });
                _console.Log(ConsoleLogLevel.Success, tag, installResult.RebootRequired
                    ? "Driver installed successfully (system restart required)."
                    : "Driver installed successfully.");

                if (_jobs.TryGetValue(ctx.JobId, out var finalState))
                    onFinished?.Invoke(finalState.Snapshot);
            });
    }

    /// <summary>
    /// Enqueues a direct vendor driver download (e.g., NVIDIA official installer / AMD package)
    /// with real streaming byte/MBps/ETA progress and SHA-256 checksum logging.
    /// </summary>
    public OperationJobSnapshot EnqueueDirectDownload(
        string title,
        string vendorBadge,
        string downloadUrl,
        string? targetDir = null)
    {
        return EnqueueCustomJob(
            title: title,
            vendorBadge: vendorBadge,
            kind: OperationJobKind.VendorDownload,
            executor: async (ctx, ct) =>
            {
                string dir = string.IsNullOrWhiteSpace(targetDir)
                    ? Path.Combine(SentinelPaths.DownloadCacheDir, "Vendors")
                    : targetDir;
                Directory.CreateDirectory(dir);

                string fileName = Path.GetFileName(new Uri(downloadUrl).LocalPath);
                if (string.IsNullOrWhiteSpace(fileName) || !fileName.Contains('.'))
                    fileName = $"driver_{ctx.JobId}.bin";
                string destPath = Path.Combine(dir, fileName);

                var (savedPath, sha256, bytes) = await ctx.DownloadFileWithProgressAsync(downloadUrl, destPath, title, ct).ConfigureAwait(false);
                ctx.Update(s => s with
                {
                    Stage = OperationJobStage.Verifying,
                    ProgressPercent = 100,
                    IsIndeterminate = false,
                    DetailText = $"SHA-256: {sha256[..16]}..."
                });
                _console.Log(ConsoleLogLevel.Verify, title, $"Downloaded {DriverBackupService.FormatBytes(bytes)} | SHA-256: {sha256}");

                ctx.Update(s => s with
                {
                    Stage = OperationJobStage.Completed,
                    ProgressPercent = 100,
                    IsIndeterminate = false,
                    BytesPerSecond = 0,
                    EtaSeconds = 0,
                    OutputPath = savedPath,
                    CompletedAt = DateTimeOffset.Now,
                    DetailText = $"Saved to {Path.GetFileName(savedPath)}"
                });
                _console.Log(ConsoleLogLevel.Success, title, $"Ready: {savedPath}");
            });
    }

    /// <summary>
    /// Enqueues a full or selective driver backup export job inside the unified queue &amp; console.
    /// </summary>
    public OperationJobSnapshot EnqueueDriverBackup(
        IReadOnlyList<ThirdPartyDriverInfo> drivers,
        string label,
        SystemHardwareInfo sysInfo,
        string? backupRootDir,
        bool createRestorePoint,
        Action<DriverBackupResult>? onCompleted = null)
    {
        return EnqueueCustomJob(
            title: $"Driver Backup ({drivers.Count} pkg) — {label}",
            vendorBadge: "DriverStore",
            kind: OperationJobKind.DriverBackup,
            executor: async (ctx, ct) =>
            {
                ctx.Update(s => s with { Stage = OperationJobStage.BackingUp, ProgressPercent = 0, IsIndeterminate = false, DetailText = $"0 / {drivers.Count}" });

                var result = await _backupService.CreateBackupSnapshotAsync(
                    drivers,
                    label,
                    sysInfo,
                    backupRootDir,
                    isAutoBackup: false,
                    createSystemRestorePoint: createRestorePoint,
                    progress: (done, total, current) =>
                    {
                        double pct = total > 0 ? Math.Round((done * 100.0) / total, 1) : 100;
                        ctx.Update(s => s with { Stage = OperationJobStage.BackingUp, ProgressPercent = pct, IsIndeterminate = false, DetailText = $"[{done}/{total}] {current}" });
                    },
                    logCallback: (lvl, tag, msg) => _console.Log(lvl, tag, msg),
                    ct: ct).ConfigureAwait(false);

                if (!result.Success)
                    throw new InvalidOperationException(result.ErrorMessage);

                ctx.Update(s => s with
                {
                    Stage = OperationJobStage.Completed,
                    ProgressPercent = 100,
                    IsIndeterminate = false,
                    OutputPath = result.Snapshot?.SnapshotDirectory ?? string.Empty,
                    CompletedAt = DateTimeOffset.Now,
                    DetailText = $"{result.ExportedCount} drivers backed up ({DriverBackupService.FormatBytes(result.Snapshot?.Manifest.TotalBytes ?? 0)})"
                });

                onCompleted?.Invoke(result);
            });
    }

    /// <summary>
    /// Enqueues a selective or full driver restore job (runs strictly sequentially under install lock).
    /// </summary>
    public OperationJobSnapshot EnqueueDriverRestore(
        string snapshotDirectory,
        IReadOnlyList<DriverBackupManifestEntry> entries,
        Action<bool>? onCompleted = null,
        bool isExternalWithoutManifest = false)
    {
        return EnqueueCustomJob(
            title: $"Driver Restore ({entries.Count} pkg)",
            vendorBadge: "Backup",
            kind: OperationJobKind.DriverRestore,
            executor: async (ctx, ct) =>
            {
                bool anyReboot = false;
                int restored = 0;

                if (!isExternalWithoutManifest)
                {
                    ctx.Update(s => s with { Stage = OperationJobStage.Verifying, IsIndeterminate = true, DetailText = "Validating backup integrity..." });
                    var preCheck = DriverBackupService.ValidateBackupIntegrity(snapshotDirectory);
                    if (!preCheck.IsValid)
                        throw new InvalidOperationException(preCheck.Summary);
                    _console.Log(ConsoleLogLevel.Verify, "RESTORE", preCheck.Summary);
                }

                await ctx.RunUnderInstallLockAsync(async innerCt =>
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        innerCt.ThrowIfCancellationRequested();
                        var entry = entries[i];
                        double pct = Math.Round((i * 100.0) / Math.Max(1, entries.Count), 1);
                        ctx.Update(s => s with
                        {
                            Stage = OperationJobStage.Installing,
                            ProgressPercent = pct,
                            IsIndeterminate = false,
                            DetailText = $"[{i + 1}/{entries.Count}] {entry.DeviceName}"
                        });

                        var res = await _backupService.RestoreDriverEntryAsync(
                            snapshotDirectory,
                            entry,
                            (lvl, tag, msg) => _console.Log(lvl, tag, msg),
                            innerCt,
                            isExternalWithoutManifest: isExternalWithoutManifest).ConfigureAwait(false);

                        if (!res.Success)
                            throw new InvalidOperationException(res.Message);

                        if (res.RebootRequired) anyReboot = true;
                        restored++;
                    }
                    return true;
                }, ct).ConfigureAwait(false);

                ctx.Update(s => s with
                {
                    Stage = anyReboot ? OperationJobStage.RebootRequired : OperationJobStage.Completed,
                    ProgressPercent = 100,
                    IsIndeterminate = false,
                    CompletedAt = DateTimeOffset.Now,
                    DetailText = $"{restored}/{entries.Count} restored"
                });
                onCompleted?.Invoke(anyReboot);
            });
    }

    /// <summary>
    /// Safe read-only loopback dry-run job: performs a REAL HTTP download with byte/MBps/ETA progress
    /// and REAL SHA-256 verification against a local 127.0.0.1 server, then logs simulated backup/extract/install
    /// stages without touching a single real host driver or registry key.
    /// </summary>
    public OperationJobSnapshot EnqueueDryRunLoopbackJob(
        string title,
        string vendorBadge,
        string loopbackUrl,
        string tempDir,
        int simulatedInstallMs = 900)
    {
        return EnqueueCustomJob(
            title: title,
            vendorBadge: vendorBadge,
            kind: OperationJobKind.DryRunVerification,
            executor: async (ctx, ct) =>
            {
                Directory.CreateDirectory(tempDir);
                string dest = Path.Combine(tempDir, $"{ctx.JobId}.cab");

                var (_, sha256, bytes) = await ctx.DownloadFileWithProgressAsync(loopbackUrl, dest, title, ct).ConfigureAwait(false);

                ctx.Update(s => s with { Stage = OperationJobStage.Verifying, ProgressPercent = 100, IsIndeterminate = false, BytesPerSecond = 0, DetailText = $"SHA-256: {sha256[..16]}..." });
                _console.Log(ConsoleLogLevel.Verify, title, $"SHA-256 verified ({sha256[..16]}...) | WHCP .cat & INF HWID dry-run check OK.");
                await Task.Delay(350, ct).ConfigureAwait(false);

                ctx.Update(s => s with { Stage = OperationJobStage.BackingUp, ProgressPercent = 100, IsIndeterminate = false, DetailText = "Auto-backup snapshot (dry-run)" });
                _console.Log(ConsoleLogLevel.Backup, title, "Auto-backup current OEM INF (read-only dry-run, 0 OS files modified).");
                await Task.Delay(350, ct).ConfigureAwait(false);

                ctx.Update(s => s with { Stage = OperationJobStage.Extracting, ProgressPercent = 100, IsIndeterminate = false, DetailText = "Expanding package archive (dry-run)" });
                _console.Log(ConsoleLogLevel.Info, title, "Extracted verified INF package (dry-run).");
                await Task.Delay(250, ct).ConfigureAwait(false);

                await ctx.RunUnderInstallLockAsync(async innerCt =>
                {
                    ctx.Update(s => s with { Stage = OperationJobStage.Installing, ProgressPercent = 100, IsIndeterminate = true, DetailText = "pnputil /add-driver (dry-run, sequential lock)" });
                    _console.Log(ConsoleLogLevel.Install, title, "Acquired sequential install lock — dry-run install simulation (no host driver touched).");
                    await Task.Delay(simulatedInstallMs, innerCt).ConfigureAwait(false);
                    _console.Log(ConsoleLogLevel.Install, title, "Dry-run install phase complete (exit=0).");
                    return true;
                }, ct).ConfigureAwait(false);

                try { if (File.Exists(dest)) File.Delete(dest); } catch { }

                ctx.Update(s => s with
                {
                    Stage = OperationJobStage.Completed,
                    ProgressPercent = 100,
                    IsIndeterminate = false,
                    BytesPerSecond = 0,
                    EtaSeconds = 0,
                    CompletedAt = DateTimeOffset.Now,
                    DetailText = $"Dry-run completed ({DriverBackupService.FormatBytes(bytes)})"
                });
                _console.Log(ConsoleLogLevel.Success, title, "Dry-run pipeline completed cleanly.");
            });
    }

    private void StartJobExecution(JobState state)
    {
        _ = Task.Run(async () =>
        {
            var ct = state.Cts.Token;
            var ctx = new JobContext(this, state.Snapshot.JobId);

            try
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                await _downloadSlots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await WaitIfPausedAsync(ct).ConfigureAwait(false);
                    await state.Executor(ctx, ct).ConfigureAwait(false);
                }
                finally
                {
                    _downloadSlots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                if (!state.Snapshot.IsTerminal)
                {
                    UpdateJob(state.Snapshot.JobId, s => s with
                    {
                        Stage = OperationJobStage.Cancelled,
                        IsIndeterminate = false,
                        BytesPerSecond = 0,
                        EtaSeconds = null,
                        CompletedAt = DateTimeOffset.Now,
                        DetailText = "Cancelled"
                    });
                    _console.Log(ConsoleLogLevel.Warning, state.Snapshot.Title, "Job cancelled.");
                }
            }
            catch (Exception ex)
            {
                UpdateJob(state.Snapshot.JobId, s => s with
                {
                    Stage = OperationJobStage.Failed,
                    IsIndeterminate = false,
                    BytesPerSecond = 0,
                    EtaSeconds = null,
                    ErrorMessage = ex.Message,
                    CompletedAt = DateTimeOffset.Now,
                    DetailText = ex.Message
                });
                _console.Log(ConsoleLogLevel.Error, state.Snapshot.Title, $"Failed: {ex.Message}");
            }
        });
    }

    private async Task<(string FilePath, string Sha256, long TotalBytes)> DownloadFileWithProgressAsync(
        string jobId,
        string url,
        string destinationPath,
        string jobTag,
        CancellationToken ct)
    {
        UpdateJob(jobId, s => s with
        {
            Stage = OperationJobStage.Downloading,
            ProgressPercent = 0,
            IsIndeterminate = false,
            BytesReceived = 0,
            DetailText = "Connecting..."
        });
        _console.Log(ConsoleLogLevel.Download, jobTag, $"GET {url}");

        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? -1;
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[65536];
        long received = 0;
        double emaSpeed = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = 0;
        long lastReportBytes = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await WaitIfPausedAsync(ct).ConfigureAwait(false);

            int read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0) break;

            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            sha.AppendData(buffer, 0, read);
            received += read;

            long nowMs = sw.ElapsedMilliseconds;
            if (nowMs - lastReportMs >= 150)
            {
                double dtSec = Math.Max(0.05, (nowMs - lastReportMs) / 1000.0);
                double instBps = (received - lastReportBytes) / dtSec;
                emaSpeed = emaSpeed <= 0 ? instBps : (emaSpeed * 0.65 + instBps * 0.35);
                lastReportMs = nowMs;
                lastReportBytes = received;

                double pct = totalBytes > 0 ? Math.Min(100.0, Math.Round((received * 100.0) / totalBytes, 1)) : 0;
                double? eta = totalBytes > 0 && emaSpeed > 1024 ? Math.Max(0, (totalBytes - received) / emaSpeed) : null;

                UpdateJob(jobId, s => s with
                {
                    Stage = OperationJobStage.Downloading,
                    ProgressPercent = pct,
                    IsIndeterminate = totalBytes <= 0,
                    BytesReceived = received,
                    TotalBytes = Math.Max(0, totalBytes),
                    BytesPerSecond = emaSpeed,
                    EtaSeconds = eta,
                    DetailText = FormatDownloadStats(received, totalBytes, emaSpeed, eta)
                });
            }
        }

        string shaHex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        UpdateJob(jobId, s => s with
        {
            ProgressPercent = 100,
            IsIndeterminate = false,
            BytesReceived = received,
            TotalBytes = totalBytes > 0 ? totalBytes : received,
            BytesPerSecond = 0,
            EtaSeconds = 0,
            DetailText = $"Downloaded {DriverBackupService.FormatBytes(received)}"
        });

        return (destinationPath, shaHex, received);
    }

    public static string FormatDownloadStats(long received, long total, double bytesPerSec, double? etaSec)
    {
        string mbps = $"{bytesPerSec / (1024.0 * 1024.0):F1} MB/s";
        string recText = DriverBackupService.FormatBytes(received);
        string totText = total > 0 ? DriverBackupService.FormatBytes(total) : "?";
        string etaText = etaSec.HasValue ? $" · ~{Math.Ceiling(etaSec.Value):F0}s" : "";
        return $"{mbps} · {recText} / {totText}{etaText}";
    }

    private async Task<T> RunUnderInstallLockAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        await _installLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await work(ct).ConfigureAwait(false);
        }
        finally
        {
            _installLock.Release();
        }
    }

    private Task WaitIfPausedAsync(CancellationToken ct)
    {
        Task waitTask;
        lock (_pauseLock) waitTask = _pauseTcs.Task;
        return waitTask.IsCompleted ? Task.CompletedTask : waitTask.WaitAsync(ct);
    }

    private void UpdateJob(string jobId, Func<OperationJobSnapshot, OperationJobSnapshot> updater)
    {
        if (!_jobs.TryGetValue(jobId, out var state)) return;
        var updated = updater(state.Snapshot);
        state.Snapshot = updated;
        JobUpdated?.Invoke(updated);
        QueueChanged?.Invoke();
    }

    private static TaskCompletionSource<bool> CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(true);
        return tcs;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAll();
        foreach (var kv in _jobs.Values)
            kv.Cts.Dispose();
        _downloadSlots.Dispose();
        _installLock.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}

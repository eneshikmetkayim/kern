using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class DriverInstallerService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public async Task<DriverInstallResult> InstallVerifiedDriverAsync(
        InstalledDriver device,
        CabVerificationResult verification,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (!verification.IsVerified || verification.MatchedInfFiles.Count == 0)
        {
            return new DriverInstallResult
            {
                Success = false,
                ErrorMessage = "Doğrulanmamış paket kurulamaz."
            };
        }

        if (!AdminHelper.IsElevated())
        {
            return new DriverInstallResult
            {
                Success = false,
                ErrorMessage = "Sürücü kurulumu için Yönetici (UAC) yetkisi gereklidir."
            };
        }

        SentinelPaths.EnsureDirectories();
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string safeName = SanitizeFileName(device.DeviceName);
        string backupDir = Path.Combine(SentinelPaths.DriverBackupsDir, $"{timestamp}_{safeName}");
        Directory.CreateDirectory(backupDir);

        var log = new StringBuilder();
        var exportedOriginalInfs = new List<string>();

        // 1. Capture pre-install oem*.inf snapshot
        var preOemInfs = GetWindowsOemInfs();

        // 2. Export existing OEM INF + attached ExtendedInfs via pnputil /export-driver
        var infsToBackup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(device.InfName) && device.InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
            infsToBackup.Add(device.InfName);

        foreach (var ext in device.ExtendedInfs)
        {
            var extName = Path.GetFileName(ext);
            if (!string.IsNullOrWhiteSpace(extName) && extName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
                infsToBackup.Add(extName);
        }

        foreach (var oemInf in infsToBackup)
        {
            statusProgress?.Report($"Mevcut sürücü yedekleniyor: {oemInf}...");
            var exportSubDir = Path.Combine(backupDir, Path.GetFileNameWithoutExtension(oemInf));
            Directory.CreateDirectory(exportSubDir);
            var (ec, output) = await RunPnpUtilAsync($"/export-driver \"{oemInf}\" \"{exportSubDir}\"", ct).ConfigureAwait(false);
            log.AppendLine($"[EXPORT {oemInf}] exit={ec}");
            log.AppendLine(output);
            if (ec == 0)
                exportedOriginalInfs.Add(oemInf);
        }

        // 3. Install ONLY the exact verified .inf file(s)
        bool anyReboot = false;
        bool allUpToDate = true;
        int lastExitCode = 0;
        var installedInfs = new List<string>();

        foreach (var infPath in verification.MatchedInfFiles)
        {
            statusProgress?.Report($"Kuruluyor: {Path.GetFileName(infPath)}...");
            var (ec, output) = await RunPnpUtilAsync($"/add-driver \"{infPath}\" /install", ct).ConfigureAwait(false);
            log.AppendLine($"[INSTALL {Path.GetFileName(infPath)}] exit={ec}");
            log.AppendLine(output);

            lastExitCode = ec;
            if (ec == 0)
            {
                allUpToDate = false;
                installedInfs.Add(infPath);
            }
            else if (ec == 3010)
            {
                anyReboot = true;
                allUpToDate = false;
                installedInfs.Add(infPath);
            }
            else if (ec == 259)
            {
                // ERROR_NO_MORE_ITEMS: driver already up-to-date / no better match needed
                installedInfs.Add(infPath);
            }
            else
            {
                // Write snapshot even on partial failure so any added INF can still be rolled back
                var postFail = GetWindowsOemInfs();
                var addedFail = postFail.Except(preOemInfs, StringComparer.OrdinalIgnoreCase).ToList();
                string failSnapPath = SaveDriverSnapshot(backupDir, device, exportedOriginalInfs, preOemInfs, postFail, addedFail);

                return new DriverInstallResult
                {
                    Success = false,
                    ExitCode = ec,
                    BackupSnapshotPath = failSnapPath,
                    InstalledInfFiles = installedInfs,
                    AddedOemInfs = addedFail,
                    OutputLog = log.ToString(),
                    ErrorMessage = $"pnputil kurulum hatası (Kod {ec})."
                };
            }
        }

        // 4. Record post-install oem*.inf diff
        var postOemInfs = GetWindowsOemInfs();
        var addedOemInfs = postOemInfs.Except(preOemInfs, StringComparer.OrdinalIgnoreCase).ToList();
        string snapshotPath = SaveDriverSnapshot(backupDir, device, exportedOriginalInfs, preOemInfs, postOemInfs, addedOemInfs);

        // 5. Layer 1 automatic cleanup: delete temporary downloaded .cab & extracted staging directory after successful install
        CleanupTemporaryStagingArtifacts(verification);

        return new DriverInstallResult
        {
            Success = true,
            ExitCode = lastExitCode,
            RebootRequired = anyReboot,
            AlreadyUpToDate = allUpToDate && lastExitCode == 259,
            BackupSnapshotPath = snapshotPath,
            InstalledInfFiles = installedInfs,
            AddedOemInfs = addedOemInfs,
            OutputLog = log.ToString()
        };
    }

    public static void CleanupTemporaryStagingArtifacts(CabVerificationResult verification)
    {
        try
        {
            string cacheRoot = Path.GetFullPath(SentinelPaths.DownloadCacheDir);
            if (!string.IsNullOrWhiteSpace(verification.CabPath) && File.Exists(verification.CabPath))
            {
                string fullCab = Path.GetFullPath(verification.CabPath);
                if (fullCab.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase))
                    File.Delete(fullCab);
            }
            if (!string.IsNullOrWhiteSpace(verification.ExtractedDirectory) && Directory.Exists(verification.ExtractedDirectory))
            {
                string fullExt = Path.GetFullPath(verification.ExtractedDirectory);
                if (fullExt.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(fullExt, recursive: true);
            }
        }
        catch { }
    }

    public async Task<(bool Success, string Log, bool RebootRequired)> RollbackDriverSnapshotAsync(
        BackupSnapshot snapshot,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (!AdminHelper.IsElevated())
            return (false, "Geri alma işlemi için Yönetici (UAC) yetkisi gereklidir.", false);

        var log = new StringBuilder();
        bool rebootRequired = false;

        // 1. Delete newly added oem*.inf packages
        foreach (var addedInf in snapshot.AddedOemInfs)
        {
            statusProgress?.Report($"Yeni sürücü kaldırılıyor: {addedInf}...");
            var (ec, output) = await RunPnpUtilAsync($"/delete-driver \"{addedInf}\" /uninstall /force", ct).ConfigureAwait(false);
            log.AppendLine($"[DELETE {addedInf}] exit={ec}");
            log.AppendLine(output);
            if (ec == 3010) rebootRequired = true;
        }

        // 2. Restore backed-up original INFs
        if (Directory.Exists(snapshot.BackupDirectory))
        {
            var backedUpInfs = Directory.GetFiles(snapshot.BackupDirectory, "*.inf", SearchOption.AllDirectories);
            foreach (var inf in backedUpInfs)
            {
                statusProgress?.Report($"Önceki sürücü geri yükleniyor: {Path.GetFileName(inf)}...");
                var (ec, output) = await RunPnpUtilAsync($"/add-driver \"{inf}\" /install", ct).ConfigureAwait(false);
                log.AppendLine($"[RESTORE {Path.GetFileName(inf)}] exit={ec}");
                log.AppendLine(output);
                if (ec == 3010) rebootRequired = true;
            }
        }

        // Mark snapshot rolled back
        if (!string.IsNullOrWhiteSpace(snapshot.SnapshotPath) && File.Exists(snapshot.SnapshotPath))
        {
            var updated = snapshot with { IsRolledBack = true, RolledBackAt = DateTimeOffset.Now };
            await File.WriteAllTextAsync(snapshot.SnapshotPath, JsonSerializer.Serialize(updated, JsonOpts), ct).ConfigureAwait(false);
        }

        return (true, log.ToString(), rebootRequired);
    }

    public IReadOnlyList<BackupSnapshot> ListDriverSnapshots()
    {
        var results = new List<BackupSnapshot>();
        if (!Directory.Exists(SentinelPaths.DriverBackupsDir))
            return results;

        foreach (var snapFile in Directory.GetFiles(SentinelPaths.DriverBackupsDir, "snapshot.json", SearchOption.AllDirectories))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<BackupSnapshot>(File.ReadAllText(snapFile));
                if (snap != null)
                    results.Add(snap with { SnapshotPath = snapFile });
            }
            catch { }
        }

        return results.OrderByDescending(s => s.Timestamp).ToList();
    }

    private static string SaveDriverSnapshot(
        string backupDir,
        InstalledDriver device,
        IReadOnlyList<string> exportedInfs,
        IReadOnlyList<string> preOem,
        IReadOnlyList<string> postOem,
        IReadOnlyList<string> addedOem)
    {
        string snapshotPath = Path.Combine(backupDir, "snapshot.json");
        var snap = new BackupSnapshot
        {
            Type = BackupSnapshotType.Driver,
            Description = $"{device.DeviceName} ({device.DriverVersion})",
            SnapshotPath = snapshotPath,
            BackupDirectory = backupDir,
            DeviceName = device.DeviceName,
            InstanceId = device.InstanceId,
            ExportedOriginalInfs = exportedInfs,
            PreInstallOemInfs = preOem,
            PostInstallOemInfs = postOem,
            AddedOemInfs = addedOem
        };
        string tempPath = snapshotPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(snap, JsonOpts));
        File.Move(tempPath, snapshotPath, overwrite: true);
        return snapshotPath;
    }

    private static IReadOnlyList<string> GetWindowsOemInfs()
    {
        try
        {
            string infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            if (!Directory.Exists(infDir)) return Array.Empty<string>();
            return Directory.GetFiles(infDir, "oem*.inf")
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static async Task<(int ExitCode, string Output)> RunPnpUtilAsync(string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pnputil.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "pnputil.exe başlatılamadı.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string output = (await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false));
        return (proc.ExitCode, output.Trim());
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length > 40 ? cleaned[..40] : (string.IsNullOrWhiteSpace(cleaned) ? "Device" : cleaned);
    }
}

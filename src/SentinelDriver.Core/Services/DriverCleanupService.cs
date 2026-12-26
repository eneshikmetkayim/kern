using System.Diagnostics;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Two-layer safe driver cleanup service:
/// - Layer 1: KERN temporary .cab downloads and extracted staging directories.
/// - Layer 2: Safe superseded Windows DriverStore (oem*.inf) package cleanup using `pnputil /delete-driver` WITHOUT `/force`.
/// NEVER deletes active drivers, critical boot/storage packages, or touches FileRepository folders directly.
/// </summary>
public sealed class DriverCleanupService
{
    private static readonly HashSet<string> ProtectedCriticalClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "DiskDrive", "SCSIAdapter", "HDC", "StorageControllers", "Volume", "Firmware", "System", "SecurityDevices"
    };

    public static (long Bytes, int FileCount) InspectDirectorySize(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return (0, 0);

        long totalBytes = 0;
        int fileCount = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(file);
                    totalBytes += fi.Length;
                    fileCount++;
                }
                catch { }
            }
        }
        catch { }

        return (totalBytes, fileCount);
    }

    public static (bool Success, long ReclaimedBytes, int RemovedFiles, string Message) CleanTemporaryCacheDirectory(
        string? cacheDir = null,
        LiveConsoleLogger? console = null)
    {
        string targetDir = string.IsNullOrWhiteSpace(cacheDir) ? SentinelPaths.DownloadCacheDir : cacheDir;
        if (!Directory.Exists(targetDir))
            return (true, 0, 0, "Geçici önbellek zaten temiz.");

        var (beforeBytes, beforeFiles) = InspectDirectorySize(targetDir);
        if (beforeFiles == 0 && beforeBytes == 0)
            return (true, 0, 0, "Geçici önbellek zaten temiz.");

        int removed = 0;
        long reclaimed = 0;
        foreach (var file in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                long len = new FileInfo(file).Length;
                File.Delete(file);
                reclaimed += len;
                removed++;
            }
            catch { }
        }

        // Remove now-empty subdirectories
        foreach (var dir in Directory.EnumerateDirectories(targetDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, false);
            }
            catch { }
        }

        string msg = $"KERN geçici önbelleği temizlendi: {removed} dosya ({SupersededDriverPackage.FormatBytes(reclaimed)}).";
        console?.Log(ConsoleLogLevel.Success, "CLEANUP", msg);
        return (true, reclaimed, removed, msg);
    }

    public async Task<DriverCleanupScanReport> ScanAsync(
        IReadOnlyList<InstalledDriver> installedDrivers,
        DriverBackupService backupService,
        string? kernCacheDir = null,
        CancellationToken ct = default)
    {
        string cachePath = string.IsNullOrWhiteSpace(kernCacheDir) ? SentinelPaths.DownloadCacheDir : kernCacheDir;
        var (cacheBytes, cacheCount) = InspectDirectorySize(cachePath);

        var thirdParty = await backupService.EnumerateThirdPartyDriversAsync(installedDrivers, ct).ConfigureAwait(false);
        var superseded = IdentifySupersededPackages(thirdParty, installedDrivers);

        long totalStoreBytes = thirdParty.Sum(d => Math.Max(0, d.EstimatedSizeBytes));
        long supersededBytes = superseded.Sum(s => Math.Max(0, s.SizeBytes));

        var activeOemSet = BuildActiveOemInfSet(installedDrivers);
        int activeThirdPartyCount = thirdParty.Count(p => activeOemSet.Contains(p.PublishedInfName));

        return new DriverCleanupScanReport
        {
            KernCachePath = cachePath,
            KernCacheBytes = cacheBytes,
            KernCacheFileCount = cacheCount,
            TotalDriverStoreBytes = totalStoreBytes,
            SupersededPackages = superseded,
            SupersededTotalBytes = supersededBytes,
            ActiveThirdPartyCount = activeThirdPartyCount
        };
    }

    /// <summary>
    /// Pure superseded DriverStore classifier (100% unit-testable):
    /// Identifies strictly older OEM packages sharing the same Original INF + Provider + Class where:
    /// 1. A strictly newer version exists in the DriverStore, AND
    /// 2. The older `oem*.inf` is NOT currently assigned to ANY installed PnP device (main or ExtendedInf), AND
    /// 3. Critical boot/storage/firmware classes are protected from automatic removal.
    /// </summary>
    public static IReadOnlyList<SupersededDriverPackage> IdentifySupersededPackages(
        IReadOnlyList<ThirdPartyDriverInfo> allThirdPartyPackages,
        IReadOnlyList<InstalledDriver> installedDrivers)
    {
        var activeOemSet = BuildActiveOemInfSet(installedDrivers);
        var superseded = new List<SupersededDriverPackage>();

        var groups = allThirdPartyPackages
            .Where(p => !string.IsNullOrWhiteSpace(p.PublishedInfName) &&
                        p.PublishedInfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(p.OriginalInfName))
            .GroupBy(p => $"{p.OriginalInfName.Trim()}|{NormalizeProviderKey(p.ProviderName)}|{p.DeviceClass.Trim()}",
                     StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var items = group.ToList();
            if (items.Count <= 1) continue;

            // Sort newest first by parsed Version, then DriverDate, then PublishedInfName
            var ordered = items
                .OrderByDescending(p => ParseVersionSafe(p.DriverVersion))
                .ThenByDescending(p => p.DriverDate ?? DateTime.MinValue)
                .ThenByDescending(p => p.PublishedInfName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var newest = ordered[0];
            var newestVer = ParseVersionSafe(newest.DriverVersion);

            for (int i = 1; i < ordered.Count; i++)
            {
                var candidate = ordered[i];
                var candVer = ParseVersionSafe(candidate.DriverVersion);

                // Must be strictly older version than the newest package in the group
                if (candVer >= newestVer && (candidate.DriverDate ?? DateTime.MinValue) >= (newest.DriverDate ?? DateTime.MinValue))
                    continue;

                bool isActive = activeOemSet.Contains(candidate.PublishedInfName);
                bool isProtected = ProtectedCriticalClasses.Contains(candidate.DeviceClass);

                // Active drivers are NEVER eligible for superseded cleanup
                if (isActive) continue;

                superseded.Add(new SupersededDriverPackage
                {
                    PublishedInfName = candidate.PublishedInfName,
                    OriginalInfName = candidate.OriginalInfName,
                    DeviceName = candidate.DeviceName,
                    ProviderName = candidate.ProviderName,
                    DeviceClass = candidate.DeviceClass,
                    OldVersion = candidate.DriverVersion,
                    NewerVersion = newest.DriverVersion,
                    DriverStoreFolder = candidate.DriverStoreFolder,
                    SizeBytes = Math.Max(0, candidate.EstimatedSizeBytes),
                    IsActiveOnDevice = false,
                    IsProtectedCritical = isProtected
                });
            }
        }

        return superseded
            .OrderByDescending(s => s.SizeBytes)
            .ThenBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Strict safety gate for post-update superseded driver cleanup (TD-007):
    /// Destructive DriverStore cleanup NEVER executes unless BOTH:
    /// (1) the replacement driver installation succeeded, AND
    /// (2) the pre-update backup snapshot passed full integrity validation (manifest, sizes, SHA-256).
    /// </summary>
    public static (bool Allowed, string Reason) CanExecutePostUpdateCleanup(
        DriverInstallResult? installResult,
        BackupIntegrityReport? backupIntegrity)
    {
        if (installResult == null || !installResult.Success)
            return (false, "Post-update cleanup blocked: replacement driver installation did not succeed.");

        if (backupIntegrity == null || !backupIntegrity.IsValid)
            return (false, $"Post-update cleanup blocked: backup integrity validation did not pass ({backupIntegrity?.PrimaryFailure.ToString() ?? "Missing"}).");

        return (true, "Replacement installation and backup integrity validation both succeeded.");
    }

    public static string BuildSafeDeleteArguments(SupersededDriverPackage package)
    {
        if (package == null || string.IsNullOrWhiteSpace(package.PublishedInfName))
            throw new ArgumentException("Geçersiz sürücü paketi.");
        if (package.IsActiveOnDevice)
            throw new InvalidOperationException($"Aktif aygıtta kullanılan '{package.PublishedInfName}' silinemez.");
        if (package.IsProtectedCritical)
            throw new InvalidOperationException($"Kritik sınıf '{package.DeviceClass}' paketi ('{package.PublishedInfName}') güvenlik nedeniyle otomatik silinemez.");

        string safeName = Path.GetFileName(package.PublishedInfName.Trim());
        if (!safeName.StartsWith("oem", StringComparison.OrdinalIgnoreCase) ||
            !safeName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Yalnızca oem*.inf paketleri silinebilir: '{safeName}'.");
        }

        // STRICTLY WITHOUT /force so Windows PnP itself double-checks no live device references it!
        return $"/delete-driver \"{safeName}\"";
    }

    public async Task<(int DeletedCount, int SkippedCount, long ReclaimedBytes, string Summary)> DeleteSupersededPackagesAsync(
        IReadOnlyList<SupersededDriverPackage> packages,
        LiveConsoleLogger? console = null,
        CancellationToken ct = default)
    {
        if (!AdminHelper.IsElevated())
            return (0, packages.Count, 0, "Eski DriverStore paketlerini temizlemek için Yönetici (UAC) yetkisi gereklidir.");

        int deleted = 0;
        int skipped = 0;
        long reclaimed = 0;

        foreach (var pkg in packages)
        {
            ct.ThrowIfCancellationRequested();
            if (pkg.IsActiveOnDevice || pkg.IsProtectedCritical)
            {
                skipped++;
                console?.Log(ConsoleLogLevel.Warning, "CLEANUP", $"Koruma kuralı nedeniyle atlandı: {pkg.PublishedInfName} ({pkg.DeviceClass})");
                continue;
            }

            string args = BuildSafeDeleteArguments(pkg);
            console?.Log(ConsoleLogLevel.Info, "CLEANUP", $"Eski paket kaldırılıyor: pnputil {args} ({pkg.OldVersion} < {pkg.NewerVersion}, {pkg.SizeText})");

            var (ec, output) = await RunPnpUtilAsync(args, ct).ConfigureAwait(false);
            if (ec == 0)
            {
                deleted++;
                reclaimed += pkg.SizeBytes;
                console?.Log(ConsoleLogLevel.Success, "CLEANUP", $"Kaldırıldı: {pkg.PublishedInfName} ({pkg.SizeText} kazanıldı)");
            }
            else
            {
                skipped++;
                console?.Log(ConsoleLogLevel.Warning, "CLEANUP", $"Kaldırılmadı ({pkg.PublishedInfName}, Kod {ec}): {output}");
            }
        }

        string summary = $"{deleted} eski paket temizlendi ({SupersededDriverPackage.FormatBytes(reclaimed)} kazanıldı), {skipped} paket korundu/atlandı.";
        return (deleted, skipped, reclaimed, summary);
    }

    private static string NormalizeProviderKey(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return string.Empty;
        return provider.Trim().TrimEnd('.', ',').Replace(",", "", StringComparison.Ordinal).Trim();
    }

    private static HashSet<string> BuildActiveOemInfSet(IReadOnlyList<InstalledDriver> installedDrivers)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in installedDrivers)
        {
            if (!string.IsNullOrWhiteSpace(d.InfName))
                set.Add(Path.GetFileName(d.InfName.Trim()));
            foreach (var ext in d.ExtendedInfs)
            {
                if (!string.IsNullOrWhiteSpace(ext))
                    set.Add(Path.GetFileName(ext.Trim()));
            }
        }
        return set;
    }

    private static Version ParseVersionSafe(string? ver)
    {
        if (string.IsNullOrWhiteSpace(ver)) return new Version(0, 0, 0, 0);
        if (Version.TryParse(ver.Trim(), out var parsed)) return parsed;
        var parts = ver.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out int n) ? Math.Max(0, n) : 0)
            .Take(4)
            .ToArray();
        return parts.Length switch
        {
            1 => new Version(parts[0], 0, 0, 0),
            2 => new Version(parts[0], parts[1], 0, 0),
            3 => new Version(parts[0], parts[1], parts[2], 0),
            4 => new Version(parts[0], parts[1], parts[2], parts[3]),
            _ => new Version(0, 0, 0, 0)
        };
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
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, $"{stdout}\n{stderr}".Trim());
    }
}

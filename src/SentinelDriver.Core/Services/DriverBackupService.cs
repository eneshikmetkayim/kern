using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Full 3rd-party OEM driver enumeration, pnputil export backup with SHA-256 manifest,
/// external folder import, installed-vs-backup diff comparison, and selective/full restore.
/// </summary>
public sealed class DriverBackupService
{
    public const string ManifestFileName = "backup-manifest.json";
    public const string InProgressMarkerFileName = ".backup-in-progress";
    public const string CompleteMarkerFileName = ".backup-complete";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly Regex OemInfRegex = new(@"\boem\d+\.inf\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyInfRegex = new(@"[\w\-\.]+\.inf\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DateVersionRegex = new(@"(\d{2}[/\.\-]\d{2}[/\.\-]\d{4}|\d{4}[/\.\-]\d{2}[/\.\-]\d{2})\s+([\d\.]+)", RegexOptions.Compiled);
    private static readonly Regex InfDriverVerRegex = new(@"^\s*DriverVer\s*=\s*([^,\r\n]+)(?:,\s*([0-9\.]+))?", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    public async Task<IReadOnlyList<ThirdPartyDriverInfo>> EnumerateThirdPartyDriversAsync(
        IReadOnlyList<InstalledDriver>? installedDrivers = null,
        CancellationToken ct = default)
    {
        return await Task.Run(async () =>
        {
            var byOemInf = new Dictionary<string, ThirdPartyDriverInfo>(StringComparer.OrdinalIgnoreCase);

            // 1. Seed from installed PnP drivers (fast, has exact device friendly names & instance IDs)
            if (installedDrivers != null)
            {
                foreach (var drv in installedDrivers)
                {
                    if (string.IsNullOrWhiteSpace(drv.InfName) || !drv.InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string key = Path.GetFileName(drv.InfName);
                    if (byOemInf.TryGetValue(key, out var existing))
                    {
                        var ids = existing.InstanceIds.ToList();
                        if (!string.IsNullOrWhiteSpace(drv.InstanceId) && !ids.Contains(drv.InstanceId, StringComparer.OrdinalIgnoreCase))
                            ids.Add(drv.InstanceId);

                        string mergedName = existing.DeviceName.Contains(drv.DeviceName, StringComparison.OrdinalIgnoreCase)
                            ? existing.DeviceName
                            : existing.DeviceName.Length < 90
                                ? $"{existing.DeviceName}, {drv.DeviceName}"
                                : existing.DeviceName;

                        byOemInf[key] = existing with { DeviceName = mergedName, InstanceIds = ids };
                    }
                    else
                    {
                        byOemInf[key] = new ThirdPartyDriverInfo
                        {
                            PublishedInfName = key,
                            OriginalInfName = key,
                            DeviceName = string.IsNullOrWhiteSpace(drv.DeviceName) ? key : drv.DeviceName,
                            DeviceClass = drv.DeviceClass,
                            ProviderName = string.IsNullOrWhiteSpace(drv.DriverProviderName) ? drv.Manufacturer : drv.DriverProviderName,
                            DriverVersion = drv.DriverVersion,
                            DriverDate = drv.DriverDate,
                            SignerName = drv.IsSigned ? "Signed" : "Unsigned",
                            InstanceIds = string.IsNullOrWhiteSpace(drv.InstanceId) ? Array.Empty<string>() : new[] { drv.InstanceId }
                        };
                    }
                }
            }

            // 2. Locale-independent DriverDatabase registry scan (HKLM\SYSTEM\DriverDatabase\DriverInfFiles + DriverPackages)
            var regFolderByOem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var regPkg in EnumerateDriverDatabaseRegistry(regFolderByOem))
            {
                if (byOemInf.TryGetValue(regPkg.PublishedInfName, out var existing))
                {
                    byOemInf[regPkg.PublishedInfName] = existing with
                    {
                        OriginalInfName = !string.IsNullOrWhiteSpace(regPkg.OriginalInfName) ? regPkg.OriginalInfName : existing.OriginalInfName,
                        ProviderName = !string.IsNullOrWhiteSpace(existing.ProviderName) ? existing.ProviderName : regPkg.ProviderName,
                        DeviceClass = !string.IsNullOrWhiteSpace(existing.DeviceClass) ? existing.DeviceClass : regPkg.DeviceClass,
                        DriverVersion = !string.IsNullOrWhiteSpace(existing.DriverVersion) ? existing.DriverVersion : regPkg.DriverVersion,
                        DriverDate = existing.DriverDate ?? regPkg.DriverDate,
                        SignerName = !string.IsNullOrWhiteSpace(regPkg.SignerName) ? regPkg.SignerName : existing.SignerName,
                        DriverStoreFolder = !string.IsNullOrWhiteSpace(regPkg.DriverStoreFolder) ? regPkg.DriverStoreFolder : existing.DriverStoreFolder,
                        EstimatedSizeBytes = regPkg.EstimatedSizeBytes > 0 ? regPkg.EstimatedSizeBytes : existing.EstimatedSizeBytes
                    };
                }
                else
                {
                    byOemInf[regPkg.PublishedInfName] = regPkg;
                }
            }

            // 3. Enrich and discover ALL remaining 3rd-party DriverStore packages via pnputil /enum-drivers (locale-independent parser)
            try
            {
                var (ec, output) = await RunPnpUtilAsync("/enum-drivers", null, ct).ConfigureAwait(false);
                if (ec == 0 && !string.IsNullOrWhiteSpace(output))
                {
                    foreach (var parsed in ParsePnpUtilEnumDrivers(output))
                    {
                        if (byOemInf.TryGetValue(parsed.PublishedInfName, out var existing))
                        {
                            bool origWasOem = string.IsNullOrWhiteSpace(existing.OriginalInfName) ||
                                              existing.OriginalInfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
                            byOemInf[parsed.PublishedInfName] = existing with
                            {
                                OriginalInfName = origWasOem && !string.IsNullOrWhiteSpace(parsed.OriginalInfName)
                                    ? parsed.OriginalInfName
                                    : existing.OriginalInfName,
                                ProviderName = !string.IsNullOrWhiteSpace(existing.ProviderName) ? existing.ProviderName : parsed.ProviderName,
                                DeviceClass = !string.IsNullOrWhiteSpace(existing.DeviceClass) && !existing.DeviceClass.Equals("Other", StringComparison.OrdinalIgnoreCase)
                                    ? existing.DeviceClass
                                    : parsed.DeviceClass,
                                DriverVersion = !string.IsNullOrWhiteSpace(existing.DriverVersion) ? existing.DriverVersion : parsed.DriverVersion,
                                DriverDate = existing.DriverDate ?? parsed.DriverDate,
                                SignerName = !string.IsNullOrWhiteSpace(parsed.SignerName) ? parsed.SignerName : existing.SignerName
                            };
                        }
                        else
                        {
                            byOemInf[parsed.PublishedInfName] = parsed;
                        }
                    }
                }
            }
            catch { }

            // 4. Resolve exact FileRepository folder & real recursive byte size per oem*.inf package
            string repoRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
            string[]? repoDirs = Directory.Exists(repoRoot) ? Directory.GetDirectories(repoRoot) : null;

            var list = byOemInf.Values.ToList();
            if (repoDirs != null && repoDirs.Length > 0)
            {
                var dirsByInf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in repoDirs)
                {
                    string folderName = Path.GetFileName(dir);
                    int idx = folderName.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase);
                    if (idx > 0)
                    {
                        string infKey = folderName[..(idx + 4)];
                        if (!dirsByInf.TryGetValue(infKey, out var bucket))
                        {
                            bucket = new List<string>();
                            dirsByInf[infKey] = bucket;
                        }
                        bucket.Add(dir);
                    }
                }

                var claimedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // First pass: exact 1:1 folder mapping from HKLM\SYSTEM\DriverDatabase\DriverInfFiles
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (string.IsNullOrWhiteSpace(item.DriverStoreFolder) &&
                        regFolderByOem.TryGetValue(item.PublishedInfName, out var folderName))
                    {
                        string candidatePath = Path.Combine(repoRoot, folderName);
                        if (Directory.Exists(candidatePath))
                        {
                            claimedDirs.Add(candidatePath);
                            long size = ComputeDirectorySizeSafe(candidatePath);
                            list[i] = item with { DriverStoreFolder = candidatePath, EstimatedSizeBytes = size };
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(item.DriverStoreFolder) && Directory.Exists(item.DriverStoreFolder))
                    {
                        claimedDirs.Add(item.DriverStoreFolder);
                        if (item.EstimatedSizeBytes <= 0)
                            list[i] = item with { EstimatedSizeBytes = ComputeDirectorySizeSafe(item.DriverStoreFolder) };
                    }
                }

                // Second pass: resolve remaining packages by OriginalInfName + INF DriverVer matching in FileRepository
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (!string.IsNullOrWhiteSpace(item.DriverStoreFolder) && item.EstimatedSizeBytes > 0)
                        continue;

                    if (string.IsNullOrWhiteSpace(item.OriginalInfName) ||
                        !dirsByInf.TryGetValue(item.OriginalInfName, out var candidates) ||
                        candidates.Count == 0)
                        continue;

                    string? chosen = ResolveBestRepositoryFolder(candidates, item.OriginalInfName, item.DriverVersion, claimedDirs);
                    if (!string.IsNullOrWhiteSpace(chosen))
                    {
                        claimedDirs.Add(chosen);
                        long size = ComputeDirectorySizeSafe(chosen);
                        list[i] = item with { DriverStoreFolder = chosen, EstimatedSizeBytes = size };
                    }
                }
            }

            return (IReadOnlyList<ThirdPartyDriverInfo>)list
                .OrderBy(d => d.DeviceClass, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads locale-independent binary Version (48-byte DriverDatabase format):
    /// Bytes[24..31] = FILETIME UTC DriverDate, Bytes[32..39] = 4 x UInt16 LE (Rev, Build, Minor, Major).
    /// </summary>
    public static (string VersionString, DateTime? DriverDate) ParseDriverDatabaseVersionBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 40)
            return (string.Empty, null);

        DateTime? date = null;
        try
        {
            long ft = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(24, 8));
            if (ft > 0)
            {
                var dt = DateTime.FromFileTimeUtc(ft);
                if (dt.Year >= 1995 && dt.Year <= 2100)
                    date = dt.Date;
            }
        }
        catch { }

        ushort rev = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(32, 2));
        ushort build = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(34, 2));
        ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(36, 2));
        ushort major = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(38, 2));

        string ver = (major | minor | build | rev) == 0 ? string.Empty : $"{major}.{minor}.{build}.{rev}";
        return (ver, date);
    }

    private static IReadOnlyList<ThirdPartyDriverInfo> EnumerateDriverDatabaseRegistry(
        Dictionary<string, string> folderByOemOut)
    {
        var results = new List<ThirdPartyDriverInfo>();
        string repoRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");

        try
        {
            using var infRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\DriverDatabase\DriverInfFiles");
            using var pkgRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\DriverDatabase\DriverPackages");
            if (infRoot == null) return results;

            foreach (var subName in infRoot.GetSubKeyNames())
            {
                if (!subName.StartsWith("oem", StringComparison.OrdinalIgnoreCase) ||
                    !subName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    using var infKey = infRoot.OpenSubKey(subName);
                    if (infKey == null) continue;

                    string? folderName = infKey.GetValue("Active")?.ToString();
                    if (string.IsNullOrWhiteSpace(folderName))
                    {
                        var defVal = infKey.GetValue(null);
                        if (defVal is string[] arr && arr.Length > 0) folderName = arr[0];
                        else if (defVal is string s) folderName = s;
                    }

                    if (string.IsNullOrWhiteSpace(folderName)) continue;
                    folderName = folderName.Trim();
                    folderByOemOut[subName] = folderName;

                    string origInf = string.Empty;
                    string provider = string.Empty;
                    string signer = string.Empty;
                    string version = string.Empty;
                    DateTime? driverDate = null;
                    long regFileSize = 0;

                    using var pkgKey = pkgRoot?.OpenSubKey(folderName);
                    if (pkgKey != null)
                    {
                        origInf = pkgKey.GetValue("InfName")?.ToString()?.Trim() ?? string.Empty;
                        provider = pkgKey.GetValue("Provider")?.ToString()?.Trim() ?? string.Empty;
                        signer = pkgKey.GetValue("SignerName")?.ToString()?.Trim() ?? string.Empty;
                        if (pkgKey.GetValue("FileSize") != null)
                        {
                            try { regFileSize = Convert.ToInt64(pkgKey.GetValue("FileSize")); } catch { }
                        }
                        if (pkgKey.GetValue("Version") is byte[] verBytes && verBytes.Length >= 40)
                        {
                            (version, driverDate) = ParseDriverDatabaseVersionBytes(verBytes);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(origInf))
                    {
                        int infIdx = folderName.IndexOf(".inf_", StringComparison.OrdinalIgnoreCase);
                        origInf = infIdx > 0 ? folderName[..(infIdx + 4)] : subName;
                    }

                    string repoDir = Path.Combine(repoRoot, folderName);
                    long diskSize = Directory.Exists(repoDir) ? ComputeDirectorySizeSafe(repoDir) : regFileSize;

                    string displayBase = !string.IsNullOrWhiteSpace(origInf)
                        ? $"{Path.GetFileNameWithoutExtension(origInf)} ({subName})"
                        : subName;

                    results.Add(new ThirdPartyDriverInfo
                    {
                        PublishedInfName = subName,
                        OriginalInfName = origInf,
                        DeviceName = !string.IsNullOrWhiteSpace(provider) ? $"{provider} — {displayBase}" : displayBase,
                        DeviceClass = "Other",
                        ProviderName = provider,
                        DriverVersion = version,
                        DriverDate = driverDate,
                        SignerName = signer,
                        DriverStoreFolder = Directory.Exists(repoDir) ? repoDir : string.Empty,
                        EstimatedSizeBytes = diskSize
                    });
                }
                catch { }
            }
        }
        catch { }

        return results;
    }

    public static string? ResolveBestRepositoryFolder(
        IReadOnlyList<string> candidateDirs,
        string originalInfName,
        string expectedVersion,
        HashSet<string> alreadyClaimed)
    {
        if (candidateDirs.Count == 0) return null;
        if (candidateDirs.Count == 1) return candidateDirs[0];

        var unclaimed = candidateDirs.Where(d => !alreadyClaimed.Contains(d)).ToList();
        var pool = unclaimed.Count > 0 ? unclaimed : candidateDirs.ToList();

        if (!string.IsNullOrWhiteSpace(expectedVersion))
        {
            string targetVer = expectedVersion.Trim();
            foreach (var dir in pool)
            {
                try
                {
                    string infPath = Path.Combine(dir, originalInfName);
                    if (!File.Exists(infPath))
                        infPath = Directory.EnumerateFiles(dir, "*.inf", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? string.Empty;
                    if (string.IsNullOrEmpty(infPath) || !File.Exists(infPath)) continue;

                    // DriverVer is always in the first few KB ([Version] section)
                    using var sr = new StreamReader(infPath);
                    char[] buf = new char[4096];
                    int read = sr.Read(buf, 0, buf.Length);
                    var m = InfDriverVerRegex.Match(new string(buf, 0, read));
                    if (m.Success && m.Groups[2].Value.Trim().Equals(targetVer, StringComparison.OrdinalIgnoreCase))
                        return dir;
                }
                catch { }
            }
        }

        return pool[0];
    }

    /// <summary>
    /// Locale-independent parser for `pnputil /enum-drivers` output across ALL 22+ Windows languages
    /// (English, Turkish `Yayımlanan Ad`/`Özgün Ad`, German, French, Spanish, Arabic, CJK, etc.).
    /// Splits records by `oem*.inf` boundaries even if blank lines are missing.
    /// </summary>
    public static IReadOnlyList<ThirdPartyDriverInfo> ParsePnpUtilEnumDrivers(string output)
    {
        var results = new List<ThirdPartyDriverInfo>();
        if (string.IsNullOrWhiteSpace(output)) return results;

        var rawLines = output.Replace("\r\n", "\n").Split('\n');
        var blocks = new List<List<(string Key, string Value)>>();
        List<(string Key, string Value)>? current = null;

        foreach (var rawLine in rawLines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                if (current != null && current.Count > 0)
                {
                    blocks.Add(current);
                    current = null;
                }
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0 || colon >= line.Length - 1) continue;

            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();

            // Start a new block whenever a new Published Name (oemXX.inf) appears — even without blank separator lines!
            if (OemInfRegex.IsMatch(val) &&
                (current == null || current.Any(kv => OemInfRegex.IsMatch(kv.Value))))
            {
                if (current != null && current.Count > 0)
                    blocks.Add(current);
                current = new List<(string Key, string Value)>();
            }

            current ??= new List<(string Key, string Value)>();
            current.Add((key, val));
        }

        if (current != null && current.Count > 0)
            blocks.Add(current);

        foreach (var fields in blocks)
        {
            if (fields.Count < 3) continue;

            string publishedInf = string.Empty;
            string originalInf = string.Empty;
            string provider = string.Empty;
            string cls = string.Empty;
            string version = string.Empty;
            DateTime? driverDate = null;
            string signer = string.Empty;

            for (int i = 0; i < fields.Count; i++)
            {
                var (k, v) = fields[i];
                if (string.IsNullOrEmpty(publishedInf) && OemInfRegex.IsMatch(v))
                {
                    publishedInf = OemInfRegex.Match(v).Value;
                    continue;
                }

                if (!string.IsNullOrEmpty(publishedInf) && string.IsNullOrEmpty(originalInf) &&
                    AnyInfRegex.IsMatch(v) && !OemInfRegex.IsMatch(v))
                {
                    originalInf = AnyInfRegex.Match(v).Value;
                    continue;
                }

                var dvMatch = DateVersionRegex.Match(v);
                if (dvMatch.Success && string.IsNullOrEmpty(version))
                {
                    string dateToken = dvMatch.Groups[1].Value;
                    string[] formats = { "MM/dd/yyyy", "dd.MM.yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "yyyy/MM/dd" };
                    if (DateTime.TryParseExact(dateToken, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        driverDate = dt;
                    version = dvMatch.Groups[2].Value;
                    continue;
                }

                if (k.Contains("Provider", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Sağlayıcı", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Anbieter", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Fournisseur", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Proveedor", StringComparison.OrdinalIgnoreCase))
                {
                    provider = v;
                }
                else if ((k.Contains("Class Name", StringComparison.OrdinalIgnoreCase) ||
                          k.Contains("Sınıf Adı", StringComparison.OrdinalIgnoreCase) ||
                          k.Contains("Klassenname", StringComparison.OrdinalIgnoreCase) ||
                          k.Contains("Nom de classe", StringComparison.OrdinalIgnoreCase) ||
                          k.Contains("Nombre de clase", StringComparison.OrdinalIgnoreCase)) && !v.StartsWith("{"))
                {
                    cls = v;
                }
                else if (k.Contains("Signer", StringComparison.OrdinalIgnoreCase) ||
                         k.Contains("İmzalayan", StringComparison.OrdinalIgnoreCase) ||
                         k.Contains("Signaturgeber", StringComparison.OrdinalIgnoreCase) ||
                         k.Contains("Signataire", StringComparison.OrdinalIgnoreCase) ||
                         k.Contains("Firmante", StringComparison.OrdinalIgnoreCase))
                {
                    signer = v;
                }
            }

            if (string.IsNullOrWhiteSpace(publishedInf))
                continue;

            // Positional fallback for any Windows OS language (CJK, Arabic, Russian, etc.)
            if (string.IsNullOrWhiteSpace(provider) && fields.Count >= 3) provider = fields[2].Value;
            if (string.IsNullOrWhiteSpace(cls) && fields.Count >= 4 && !fields[3].Value.StartsWith("{")) cls = fields[3].Value;

            string fallbackName = !string.IsNullOrWhiteSpace(originalInf)
                ? $"{Path.GetFileNameWithoutExtension(originalInf)} ({publishedInf})"
                : publishedInf;

            results.Add(new ThirdPartyDriverInfo
            {
                PublishedInfName = publishedInf,
                OriginalInfName = string.IsNullOrWhiteSpace(originalInf) ? publishedInf : originalInf,
                DeviceName = !string.IsNullOrWhiteSpace(provider) ? $"{provider} — {fallbackName}" : fallbackName,
                DeviceClass = string.IsNullOrWhiteSpace(cls) ? "Other" : cls,
                ProviderName = provider,
                DriverVersion = version,
                DriverDate = driverDate,
                SignerName = signer
            });
        }

        return results;
    }

    public async Task<DriverBackupResult> CreateBackupSnapshotAsync(
        IReadOnlyList<ThirdPartyDriverInfo> driversToBackup,
        string label,
        SystemHardwareInfo sysInfo,
        string? backupRootDir = null,
        bool isAutoBackup = false,
        bool createSystemRestorePoint = false,
        Action<int, int, string>? progress = null,
        Action<ConsoleLogLevel, string, string>? logCallback = null,
        CancellationToken ct = default)
    {
        if (driversToBackup.Count == 0)
            return new DriverBackupResult { Success = false, ErrorMessage = "No drivers selected for backup." };

        string root = string.IsNullOrWhiteSpace(backupRootDir) ? SentinelPaths.DriverBackupsDir : backupRootDir;
        Directory.CreateDirectory(root);

        string safeLabel = SanitizeFolderSegment(string.IsNullOrWhiteSpace(label) ? (isAutoBackup ? "auto" : "manual") : label);
        string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string snapshotDir = Path.Combine(root, $"{timestamp}_{safeLabel}");
        Directory.CreateDirectory(snapshotDir);

        string inProgressMarker = Path.Combine(snapshotDir, InProgressMarkerFileName);
        await File.WriteAllTextAsync(inProgressMarker, DateTimeOffset.UtcNow.ToString("O"), ct).ConfigureAwait(false);

        string jobTag = isAutoBackup ? "AUTO-BACKUP" : "BACKUP";
        logCallback?.Invoke(ConsoleLogLevel.Backup, jobTag, $"Starting driver backup ({driversToBackup.Count} package(s)) -> {snapshotDir}");

        bool restorePointCreated = false;
        if (createSystemRestorePoint)
        {
            if (AdminHelper.IsElevated())
            {
                logCallback?.Invoke(ConsoleLogLevel.Backup, jobTag, "Creating Windows System Restore Point...");
                restorePointCreated = await TryCreateSystemRestorePointAsync($"SentinelDriver Backup ({safeLabel})", ct).ConfigureAwait(false);
                logCallback?.Invoke(
                    restorePointCreated ? ConsoleLogLevel.Success : ConsoleLogLevel.Warning,
                    jobTag,
                    restorePointCreated ? "System Restore Point created." : "System Restore Point could not be created (System Protection may be disabled).");
            }
            else
            {
                logCallback?.Invoke(ConsoleLogLevel.Warning, jobTag, "Skipping System Restore Point creation (requires Administrator elevation).");
            }
        }

        var manifestEntries = new List<DriverBackupManifestEntry>();
        int exported = 0;
        int failed = 0;
        long totalBytes = 0;

        for (int i = 0; i < driversToBackup.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var drv = driversToBackup[i];
            string oemInf = Path.GetFileName(drv.PublishedInfName);
            string subName = SanitizeFolderSegment($"{Path.GetFileNameWithoutExtension(oemInf)}_{Path.GetFileNameWithoutExtension(drv.OriginalInfName)}");
            string subDir = Path.Combine(snapshotDir, subName);
            Directory.CreateDirectory(subDir);

            progress?.Invoke(i, driversToBackup.Count, $"{oemInf} — {drv.DeviceName}");
            logCallback?.Invoke(ConsoleLogLevel.Backup, jobTag, $"[{i + 1}/{driversToBackup.Count}] Exporting {oemInf} ({drv.DeviceName})...");

            var (ec, output) = await RunPnpUtilAsync($"/export-driver \"{oemInf}\" \"{subDir}\"", null, ct).ConfigureAwait(false);
            if (ec == 0)
            {
                string? exportedInf = Directory.GetFiles(subDir, "*.inf", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(exportedInf))
                {
                    var payloadFiles = BuildPayloadFileChecksums(snapshotDir, subDir);
                    long dirSize = payloadFiles.Sum(f => f.SizeBytes);
                    string sha256 = ComputeFileSha256(exportedInf);
                    string relPath = Path.GetRelativePath(snapshotDir, exportedInf);
                    totalBytes += dirSize;
                    exported++;

                    manifestEntries.Add(new DriverBackupManifestEntry
                    {
                        PublishedInfName = oemInf,
                        OriginalInfName = string.IsNullOrWhiteSpace(drv.OriginalInfName) ? Path.GetFileName(exportedInf) : drv.OriginalInfName,
                        Subfolder = subName,
                        InfRelativePath = relPath,
                        DeviceName = drv.DeviceName,
                        ProviderName = drv.ProviderName,
                        DriverVersion = drv.DriverVersion,
                        DriverDate = drv.DriverDate?.ToString("yyyy-MM-dd") ?? string.Empty,
                        DeviceClass = drv.DeviceClass,
                        InfSha256 = sha256,
                        SizeBytes = dirSize,
                        PayloadFiles = payloadFiles
                    });
                    logCallback?.Invoke(ConsoleLogLevel.Success, jobTag, $"Exported {oemInf} ({FormatBytes(dirSize)}, {payloadFiles.Count} file(s), SHA-256 {sha256[..12]}...)");
                }
                else
                {
                    failed++;
                    logCallback?.Invoke(ConsoleLogLevel.Warning, jobTag, $"pnputil exited 0 for {oemInf} but no .inf file was found in export folder.");
                }
            }
            else
            {
                failed++;
                string brief = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? $"exit {ec}";
                logCallback?.Invoke(ConsoleLogLevel.Error, jobTag, $"Export failed for {oemInf}: {brief} (exit {ec})");
            }
        }

        progress?.Invoke(driversToBackup.Count, driversToBackup.Count, "Writing manifest...");

        var completedUtc = DateTimeOffset.UtcNow;
        var manifest = new DriverBackupManifest
        {
            SchemaVersion = 2,
            SnapshotId = Guid.NewGuid().ToString("N")[..12],
            Label = string.IsNullOrWhiteSpace(label) ? safeLabel : label.Trim(),
            CreatedUtc = completedUtc,
            CompletedUtc = exported > 0 ? completedUtc : null,
            IsComplete = exported > 0,
            MachineModel = $"{sysInfo.SystemManufacturer} {sysInfo.SystemModel}".Trim(),
            BaseBoard = $"{sysInfo.BaseBoardManufacturer} {sysInfo.BaseBoardProduct}".Trim(),
            BiosVersion = sysInfo.BiosVersion,
            OsBuild = sysInfo.OsBuild,
            IsAutoBackup = isAutoBackup,
            DriverCount = manifestEntries.Count,
            TotalBytes = totalBytes,
            Entries = manifestEntries
        };

        string manifestPath = Path.Combine(snapshotDir, ManifestFileName);
        await WriteManifestAsync(manifestPath, manifest, ct).ConfigureAwait(false);
        if (exported > 0 && File.Exists(inProgressMarker))
        {
            try { File.Delete(inProgressMarker); } catch { }
        }

        logCallback?.Invoke(
            exported > 0 ? ConsoleLogLevel.Success : ConsoleLogLevel.Error,
            jobTag,
            $"Backup complete: {exported} exported, {failed} failed, total {FormatBytes(totalBytes)}.");

        var summary = new DriverBackupSnapshotSummary
        {
            SnapshotDirectory = snapshotDir,
            ManifestPath = manifestPath,
            Manifest = manifest,
            IsExternalImport = false
        };

        return new DriverBackupResult
        {
            Success = exported > 0,
            Snapshot = summary,
            ExportedCount = exported,
            FailedCount = failed,
            RestorePointCreated = restorePointCreated,
            ErrorMessage = exported == 0 ? "No driver packages could be exported." : string.Empty
        };
    }

    public async Task<DriverBackupResult> CreateAutoBackupForDeviceAsync(
        InstalledDriver device,
        SystemHardwareInfo sysInfo,
        string? backupRootDir = null,
        Action<ConsoleLogLevel, string, string>? logCallback = null,
        CancellationToken ct = default)
    {
        var targets = new List<ThirdPartyDriverInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddInf(string inf)
        {
            string file = Path.GetFileName(inf);
            if (string.IsNullOrWhiteSpace(file) || !file.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
                return;
            if (!seen.Add(file)) return;
            targets.Add(new ThirdPartyDriverInfo
            {
                PublishedInfName = file,
                OriginalInfName = file,
                DeviceName = device.DeviceName,
                DeviceClass = device.DeviceClass,
                ProviderName = string.IsNullOrWhiteSpace(device.DriverProviderName) ? device.Manufacturer : device.DriverProviderName,
                DriverVersion = device.DriverVersion,
                DriverDate = device.DriverDate,
                SignerName = device.IsSigned ? "Signed" : "Unsigned"
            });
        }

        TryAddInf(device.InfName);
        foreach (var ext in device.ExtendedInfs)
            TryAddInf(ext);

        if (targets.Count == 0)
        {
            logCallback?.Invoke(ConsoleLogLevel.Backup, "AUTO-BACKUP", $"Current driver for {device.DeviceName} is inbox ({device.InfName}); skipping OEM export.");
            return new DriverBackupResult { Success = true, ExportedCount = 0 };
        }

        return await CreateBackupSnapshotAsync(
            targets,
            label: $"auto_{SanitizeFolderSegment(device.DeviceName)}",
            sysInfo: sysInfo,
            backupRootDir: backupRootDir,
            isAutoBackup: true,
            createSystemRestorePoint: false,
            progress: null,
            logCallback: logCallback,
            ct: ct).ConfigureAwait(false);
    }

    public static IReadOnlyList<DriverBackupFileChecksum> BuildPayloadFileChecksums(string snapshotDir, string subDir)
    {
        var files = new List<DriverBackupFileChecksum>();
        if (!Directory.Exists(subDir)) return files;

        foreach (var fullPath in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(fullPath);
            files.Add(new DriverBackupFileChecksum
            {
                RelativePath = Path.GetRelativePath(snapshotDir, fullPath),
                SizeBytes = fi.Length,
                Sha256 = ComputeFileSha256(fullPath)
            });
        }

        return files;
    }

    /// <summary>
    /// Writes backup-manifest.json atomically (temp file -> flush -> atomic replace) and writes
    /// the `.backup-complete` marker ONLY when `manifest.IsComplete == true`.
    /// </summary>
    public static async Task WriteManifestAsync(string manifestPath, DriverBackupManifest manifest, CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        string tempPath = manifestPath + ".tmp";
        string json = JsonSerializer.Serialize(manifest, JsonOpts);
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, useAsync: true))
        await using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            await writer.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(tempPath, manifestPath, overwrite: true);

        if (!string.IsNullOrWhiteSpace(dir))
        {
            string completeMarker = Path.Combine(dir, CompleteMarkerFileName);
            if (manifest.IsComplete)
            {
                string markerTmp = completeMarker + ".tmp";
                await File.WriteAllTextAsync(markerTmp, (manifest.CompletedUtc ?? DateTimeOffset.UtcNow).ToString("O"), ct).ConfigureAwait(false);
                File.Move(markerTmp, completeMarker, overwrite: true);
            }
            else if (File.Exists(completeMarker))
            {
                try { File.Delete(completeMarker); } catch { }
            }
        }
    }

    /// <summary>
    /// Comprehensive read-only backup integrity validator (TD-007).
    /// Rejects missing/malformed manifests, incomplete backup markers, path traversal,
    /// missing payload files, byte size mismatches, and SHA-256 hash mismatches.
    /// NEVER mutates or deletes any backup files.
    /// </summary>
    public static BackupIntegrityReport ValidateBackupIntegrity(
        string snapshotDirectory,
        DriverBackupManifestEntry? targetEntry = null)
    {
        var errors = new List<string>();
        var primaryFailure = BackupIntegrityFailureKind.None;

        void RecordFailure(BackupIntegrityFailureKind kind, string message)
        {
            if (primaryFailure == BackupIntegrityFailureKind.None)
                primaryFailure = kind;
            errors.Add(message);
        }

        if (string.IsNullOrWhiteSpace(snapshotDirectory) || !Directory.Exists(snapshotDirectory))
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.DirectoryMissing,
                Errors = new[] { $"Backup directory does not exist: '{snapshotDirectory}'." }
            };
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(snapshotDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        }
        catch (Exception ex)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.IoError,
                Errors = new[] { $"Invalid backup directory path: {ex.Message}" }
            };
        }

        if (File.Exists(Path.Combine(snapshotDirectory, InProgressMarkerFileName)))
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.IncompleteBackup,
                Errors = new[] { "Backup directory still contains an in-progress marker (.backup-in-progress); backup was interrupted and is incomplete." }
            };
        }

        string manifestPath = Path.Combine(snapshotDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.MissingManifest,
                Errors = new[] { $"Backup manifest file '{ManifestFileName}' is missing." }
            };
        }

        DriverBackupManifest? manifest;
        try
        {
            string rawJson = File.ReadAllText(manifestPath);
            manifest = JsonSerializer.Deserialize<DriverBackupManifest>(rawJson);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.AccessDenied,
                Errors = new[] { $"Access denied reading manifest: {ex.Message}" }
            };
        }
        catch (JsonException ex)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.MalformedManifest,
                Errors = new[] { $"Malformed JSON in backup manifest: {ex.Message}" }
            };
        }
        catch (IOException ex)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.IoError,
                Errors = new[] { $"I/O error reading backup manifest: {ex.Message}" }
            };
        }

        if (manifest == null)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.MalformedManifest,
                Errors = new[] { "Backup manifest deserialized to null." }
            };
        }

        if (manifest.SchemaVersion <= 0 || !manifest.IsComplete)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.IncompleteBackup,
                Manifest = manifest,
                Errors = new[] { "Backup manifest indicates an incomplete or unsupported backup schema." }
            };
        }

        if (manifest.SchemaVersion >= 2 && !File.Exists(Path.Combine(snapshotDirectory, CompleteMarkerFileName)))
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.IncompleteBackup,
                Manifest = manifest,
                Errors = new[] { $"Completion marker '{CompleteMarkerFileName}' is missing; backup cannot be trusted as complete." }
            };
        }

        var entriesToValidate = targetEntry != null
            ? new[] { targetEntry }
            : (IReadOnlyList<DriverBackupManifestEntry>)(manifest.Entries ?? Array.Empty<DriverBackupManifestEntry>());

        if (entriesToValidate.Count == 0)
        {
            return new BackupIntegrityReport
            {
                IsValid = false,
                PrimaryFailure = BackupIntegrityFailureKind.EmptyManifest,
                Manifest = manifest,
                Errors = new[] { "Backup manifest contains zero driver entries." }
            };
        }

        int verifiedFiles = 0;
        int missingFiles = 0;
        int sizeMismatches = 0;
        int hashMismatches = 0;

        foreach (var entry in entriesToValidate)
        {
            if (string.IsNullOrWhiteSpace(entry.InfRelativePath))
            {
                missingFiles++;
                RecordFailure(BackupIntegrityFailureKind.MissingPayloadFile, $"Entry '{entry.DeviceName}' has an empty InfRelativePath.");
                continue;
            }

            if (!TryResolveContainedPath(fullRoot, snapshotDirectory, entry.InfRelativePath, out string infFullPath))
            {
                RecordFailure(BackupIntegrityFailureKind.PathTraversalDetected, $"Entry '{entry.DeviceName}' references path outside snapshot root: '{entry.InfRelativePath}'.");
                continue;
            }

            if (!File.Exists(infFullPath))
            {
                missingFiles++;
                RecordFailure(BackupIntegrityFailureKind.MissingPayloadFile, $"Missing backup INF file: '{entry.InfRelativePath}'.");
            }
            else if (string.IsNullOrWhiteSpace(entry.InfSha256))
            {
                RecordFailure(BackupIntegrityFailureKind.MissingChecksum, $"Entry '{entry.OriginalInfName}' is missing an expected SHA-256 checksum.");
            }
            else
            {
                try
                {
                    string actualInfSha = ComputeFileSha256(infFullPath);
                    if (!actualInfSha.Equals(entry.InfSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        hashMismatches++;
                        RecordFailure(BackupIntegrityFailureKind.HashMismatch,
                            $"SHA-256 mismatch for '{entry.InfRelativePath}': expected {entry.InfSha256}, actual {actualInfSha}.");
                    }
                    else if (entry.PayloadFiles == null || entry.PayloadFiles.Count == 0)
                    {
                        verifiedFiles++;
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    RecordFailure(BackupIntegrityFailureKind.AccessDenied, $"Access denied hashing '{entry.InfRelativePath}': {ex.Message}");
                }
                catch (IOException ex)
                {
                    RecordFailure(BackupIntegrityFailureKind.IoError, $"I/O error hashing '{entry.InfRelativePath}': {ex.Message}");
                }
            }

            // Validate every recorded payload file (size + SHA-256)
            if (entry.PayloadFiles != null && entry.PayloadFiles.Count > 0)
            {
                foreach (var pf in entry.PayloadFiles)
                {
                    if (!TryResolveContainedPath(fullRoot, snapshotDirectory, pf.RelativePath, out string payloadFullPath))
                    {
                        RecordFailure(BackupIntegrityFailureKind.PathTraversalDetected, $"Payload path escapes snapshot root: '{pf.RelativePath}'.");
                        continue;
                    }

                    if (!File.Exists(payloadFullPath))
                    {
                        missingFiles++;
                        RecordFailure(BackupIntegrityFailureKind.MissingPayloadFile, $"Missing backup payload file: '{pf.RelativePath}'.");
                        continue;
                    }

                    try
                    {
                        long actualSize = new FileInfo(payloadFullPath).Length;
                        if (pf.SizeBytes >= 0 && actualSize != pf.SizeBytes)
                        {
                            sizeMismatches++;
                            RecordFailure(BackupIntegrityFailureKind.SizeMismatch,
                                $"Byte size mismatch for '{pf.RelativePath}': expected {pf.SizeBytes} B, actual {actualSize} B.");
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(pf.Sha256))
                        {
                            RecordFailure(BackupIntegrityFailureKind.MissingChecksum, $"Payload file '{pf.RelativePath}' is missing expected SHA-256 hash.");
                            continue;
                        }

                        string actualSha = ComputeFileSha256(payloadFullPath);
                        if (!actualSha.Equals(pf.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            hashMismatches++;
                            RecordFailure(BackupIntegrityFailureKind.HashMismatch,
                                $"SHA-256 mismatch for '{pf.RelativePath}': expected {pf.Sha256}, actual {actualSha}.");
                            continue;
                        }

                        verifiedFiles++;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        RecordFailure(BackupIntegrityFailureKind.AccessDenied, $"Access denied verifying '{pf.RelativePath}': {ex.Message}");
                    }
                    catch (IOException ex)
                    {
                        RecordFailure(BackupIntegrityFailureKind.IoError, $"I/O error verifying '{pf.RelativePath}': {ex.Message}");
                    }
                }
            }
        }

        return new BackupIntegrityReport
        {
            IsValid = errors.Count == 0 && verifiedFiles > 0,
            PrimaryFailure = errors.Count == 0 ? BackupIntegrityFailureKind.None : primaryFailure,
            Manifest = manifest,
            VerifiedFiles = verifiedFiles,
            MissingFiles = missingFiles,
            SizeMismatchFiles = sizeMismatches,
            HashMismatchFiles = hashMismatches,
            Errors = errors
        };
    }

    private static bool TryResolveContainedPath(string fullRootWithSeparator, string snapshotDir, string relativePath, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return false;

        try
        {
            string candidate = Path.GetFullPath(Path.Combine(snapshotDir, relativePath));
            if (!candidate.StartsWith(fullRootWithSeparator, StringComparison.OrdinalIgnoreCase))
                return false;
            resolvedFullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static DriverBackupManifest? ReadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<DriverBackupManifest>(File.ReadAllText(manifestPath));
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<DriverBackupSnapshotSummary> ListSnapshots(string? backupRootDir = null)
    {
        string root = string.IsNullOrWhiteSpace(backupRootDir) ? SentinelPaths.DriverBackupsDir : backupRootDir;
        if (!Directory.Exists(root)) return Array.Empty<DriverBackupSnapshotSummary>();

        var results = new List<DriverBackupSnapshotSummary>();
        foreach (var manifestFile in Directory.GetFiles(root, ManifestFileName, SearchOption.AllDirectories))
        {
            var manifest = ReadManifest(manifestFile);
            if (manifest == null) continue;
            string dir = Path.GetDirectoryName(manifestFile) ?? root;
            results.Add(new DriverBackupSnapshotSummary
            {
                SnapshotDirectory = dir,
                ManifestPath = manifestFile,
                Manifest = manifest,
                IsExternalImport = false
            });
        }

        return results.OrderByDescending(s => s.Manifest.CreatedUtc).ToList();
    }

    public DriverBackupSnapshotSummary? LoadSnapshotFromFolder(string folderPath, bool isExternal = true)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return null;

        string manifestPath = Path.Combine(folderPath, ManifestFileName);
        var manifest = ReadManifest(manifestPath);
        if (manifest != null)
        {
            return new DriverBackupSnapshotSummary
            {
                SnapshotDirectory = folderPath,
                ManifestPath = manifestPath,
                Manifest = manifest,
                IsExternalImport = isExternal
            };
        }

        // Synthesize snapshot from raw .inf files in an external folder
        var infFiles = Directory.GetFiles(folderPath, "*.inf", SearchOption.AllDirectories);
        if (infFiles.Length == 0) return null;

        var entries = new List<DriverBackupManifestEntry>();
        long totalBytes = 0;
        foreach (var inf in infFiles)
        {
            string? infDir = Path.GetDirectoryName(inf);
            long size = infDir != null ? ComputeDirectorySizeSafe(infDir) : new FileInfo(inf).Length;
            totalBytes += size;
            string fileName = Path.GetFileName(inf);
            entries.Add(new DriverBackupManifestEntry
            {
                PublishedInfName = fileName,
                OriginalInfName = fileName,
                Subfolder = infDir != null ? Path.GetRelativePath(folderPath, infDir) : ".",
                InfRelativePath = Path.GetRelativePath(folderPath, inf),
                DeviceName = Path.GetFileNameWithoutExtension(fileName),
                ProviderName = "External INF",
                DriverVersion = "-",
                DeviceClass = "External",
                InfSha256 = ComputeFileSha256(inf),
                SizeBytes = size
            });
        }

        var synthesized = new DriverBackupManifest
        {
            SchemaVersion = 1,
            SnapshotId = "ext_" + Guid.NewGuid().ToString("N")[..8],
            Label = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            CreatedUtc = Directory.GetLastWriteTimeUtc(folderPath),
            DriverCount = entries.Count,
            TotalBytes = totalBytes,
            Entries = entries
        };

        return new DriverBackupSnapshotSummary
        {
            SnapshotDirectory = folderPath,
            ManifestPath = string.Empty,
            Manifest = synthesized,
            IsExternalImport = isExternal
        };
    }

    public static IReadOnlyList<DriverRestoreEntryDiff> CompareSnapshotWithInstalled(
        DriverBackupManifest manifest,
        IReadOnlyList<InstalledDriver> installedDrivers)
    {
        var diffs = new List<DriverRestoreEntryDiff>(manifest.Entries.Count);

        foreach (var entry in manifest.Entries)
        {
            InstalledDriver? match = installedDrivers.FirstOrDefault(d =>
                (!string.IsNullOrWhiteSpace(entry.PublishedInfName) && d.InfName.Equals(entry.PublishedInfName, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(entry.DeviceName) && d.DeviceName.Equals(entry.DeviceName, StringComparison.OrdinalIgnoreCase)));

            if (match == null)
            {
                diffs.Add(new DriverRestoreEntryDiff
                {
                    Entry = entry,
                    InstalledVersion = "-",
                    Status = DriverRestoreComparisonStatus.MissingOnSystem
                });
            }
            else if (!string.IsNullOrWhiteSpace(entry.DriverVersion) &&
                     !string.IsNullOrWhiteSpace(match.DriverVersion) &&
                     entry.DriverVersion.Trim().Equals(match.DriverVersion.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add(new DriverRestoreEntryDiff
                {
                    Entry = entry,
                    InstalledVersion = match.DriverVersion,
                    Status = DriverRestoreComparisonStatus.SameVersion
                });
            }
            else
            {
                diffs.Add(new DriverRestoreEntryDiff
                {
                    Entry = entry,
                    InstalledVersion = string.IsNullOrWhiteSpace(match.DriverVersion) ? "-" : match.DriverVersion,
                    Status = DriverRestoreComparisonStatus.DifferentVersionRestorable
                });
            }
        }

        return diffs;
    }

    public static (int Verified, int Mismatched, int Missing) VerifyManifestInfHashes(DriverBackupSnapshotSummary snapshot)
    {
        int verified = 0, mismatched = 0, missing = 0;
        foreach (var entry in snapshot.Manifest.Entries)
        {
            string fullPath = Path.Combine(snapshot.SnapshotDirectory, entry.InfRelativePath);
            if (!File.Exists(fullPath))
            {
                missing++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(entry.InfSha256))
            {
                verified++;
                continue;
            }
            string actual = ComputeFileSha256(fullPath);
            if (actual.Equals(entry.InfSha256, StringComparison.OrdinalIgnoreCase)) verified++;
            else mismatched++;
        }
        return (verified, mismatched, missing);
    }

    public static bool DeleteSnapshot(string snapshotDirectory)
    {
        if (string.IsNullOrWhiteSpace(snapshotDirectory) || !Directory.Exists(snapshotDirectory))
            return false;

        // Safety guardrail: only delete folders containing our backup-manifest.json
        if (!File.Exists(Path.Combine(snapshotDirectory, ManifestFileName)))
            return false;

        Directory.Delete(snapshotDirectory, recursive: true);
        return true;
    }

    public async Task<DriverRestoreResult> RestoreDriverEntryAsync(
        string snapshotDirectory,
        DriverBackupManifestEntry entry,
        Action<ConsoleLogLevel, string, string>? logCallback = null,
        CancellationToken ct = default,
        bool isExternalWithoutManifest = false)
    {
        string tag = "RESTORE";

        // 1. Validate backup integrity BEFORE elevation/pnputil; NEVER mutate or delete backup files on failure!
        if (!isExternalWithoutManifest)
        {
            var integrity = ValidateBackupIntegrity(snapshotDirectory, entry);
            if (!integrity.IsValid)
            {
                string msg = $"Backup integrity check failed ({integrity.PrimaryFailure}); restore aborted without modifying backup data: {string.Join(" | ", integrity.Errors)}";
                logCallback?.Invoke(ConsoleLogLevel.Error, tag, msg);
                return new DriverRestoreResult
                {
                    Success = false,
                    ExitCode = -2,
                    IntegrityFailure = integrity.PrimaryFailure,
                    Message = msg
                };
            }
            logCallback?.Invoke(ConsoleLogLevel.Verify, tag, $"Integrity verified ({integrity.VerifiedFiles} file(s), size + SHA-256 OK).");
        }
        else
        {
            string extInfPath = Path.Combine(snapshotDirectory, entry.InfRelativePath);
            if (!File.Exists(extInfPath))
            {
                string msg = $"External backup INF file not found: {extInfPath}";
                logCallback?.Invoke(ConsoleLogLevel.Error, tag, msg);
                return new DriverRestoreResult
                {
                    Success = false,
                    ExitCode = 2,
                    IntegrityFailure = BackupIntegrityFailureKind.MissingPayloadFile,
                    Message = msg
                };
            }
            if (!string.IsNullOrWhiteSpace(entry.InfSha256))
            {
                string actual = ComputeFileSha256(extInfPath);
                if (!actual.Equals(entry.InfSha256, StringComparison.OrdinalIgnoreCase))
                {
                    string msg = $"SHA-256 verification failed for external INF {entry.OriginalInfName}; restore aborted.";
                    logCallback?.Invoke(ConsoleLogLevel.Error, tag, msg);
                    return new DriverRestoreResult
                    {
                        Success = false,
                        ExitCode = -2,
                        IntegrityFailure = BackupIntegrityFailureKind.HashMismatch,
                        Message = msg
                    };
                }
            }
        }

        if (!AdminHelper.IsElevated())
        {
            string msg = "Administrator privileges (UAC) are required to restore drivers.";
            logCallback?.Invoke(ConsoleLogLevel.Error, tag, msg);
            return new DriverRestoreResult { Success = false, ExitCode = 5, Message = msg };
        }

        string infFullPath = Path.Combine(snapshotDirectory, entry.InfRelativePath);
        try
        {
            logCallback?.Invoke(ConsoleLogLevel.Install, tag, $"Executing: pnputil /add-driver \"{Path.GetFileName(infFullPath)}\" /install");
            var (ec, output) = await RunPnpUtilAsync(
                $"/add-driver \"{infFullPath}\" /install",
                line => logCallback?.Invoke(ConsoleLogLevel.Install, tag, line),
                ct).ConfigureAwait(false);

            bool ok = ec is 0 or 3010 or 259;
            bool reboot = ec == 3010;
            logCallback?.Invoke(
                ok ? ConsoleLogLevel.Success : ConsoleLogLevel.Error,
                tag,
                ok
                    ? $"Restore completed for {entry.DeviceName} (exit={ec}{(reboot ? ", reboot required" : "")})."
                    : $"pnputil restore failed for {entry.DeviceName} (exit={ec}).");

            return new DriverRestoreResult
            {
                Success = ok,
                ExitCode = ec,
                RebootRequired = reboot,
                Message = ok ? $"Exit {ec}" : $"pnputil exit {ec}: {output.Split('\n').FirstOrDefault()}"
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            string msg = $"Permission error during driver restore (existing backup preserved): {ex.Message}";
            logCallback?.Invoke(ConsoleLogLevel.Error, tag, msg);
            return new DriverRestoreResult { Success = false, ExitCode = 5, IntegrityFailure = BackupIntegrityFailureKind.AccessDenied, Message = msg };
        }
        catch (IOException ex)
        {
            string msg = $"Disk I/O error during driver restore (existing backup preserved): {ex.Message}";
            logCallback?.Invoke(ConsoleLogLevel.Error, tag, msg);
            return new DriverRestoreResult { Success = false, ExitCode = -3, IntegrityFailure = BackupIntegrityFailureKind.IoError, Message = msg };
        }
        catch (OperationCanceledException)
        {
            string msg = "Driver restore interrupted/cancelled; existing backup data preserved intact.";
            logCallback?.Invoke(ConsoleLogLevel.Warning, tag, msg);
            return new DriverRestoreResult { Success = false, ExitCode = -4, Message = msg };
        }
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    public static long ComputeDirectorySizeSafe(string dir)
    {
        try
        {
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private static async Task<bool> TryCreateSystemRestorePointAsync(string description, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            try
            {
                var scope = new ManagementScope(@"\\localhost\root\default");
                scope.Connect();
                using var srClass = new ManagementClass(scope, new ManagementPath("SystemRestore"), new ObjectGetOptions());
                using var inParams = srClass.GetMethodParameters("CreateRestorePoint");
                inParams["Description"] = description;
                inParams["RestorePointType"] = 10; // DEVICE_DRIVER_INSTALL
                inParams["EventType"] = 100;       // BEGIN_SYSTEM_CHANGE
                using var outParams = srClass.InvokeMethod("CreateRestorePoint", inParams, null);
                uint ret = outParams?["ReturnValue"] is uint u ? u : 1u;
                return ret == 0;
            }
            catch
            {
                return false;
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task<(int ExitCode, string Output)> RunPnpUtilAsync(
        string args,
        Action<string>? lineCallback,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pnputil.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "Failed to start pnputil.exe");

        var sb = new StringBuilder();

        async Task PumpAsync(StreamReader reader)
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                lock (sb) sb.AppendLine(line);
                if (!string.IsNullOrWhiteSpace(line))
                    lineCallback?.Invoke(line.Trim());
            }
        }

        var outTask = PumpAsync(proc.StandardOutput);
        var errTask = PumpAsync(proc.StandardError);
        await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(ct)).ConfigureAwait(false);
        return (proc.ExitCode, sb.ToString().Trim());
    }

    private static string SanitizeFolderSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (invalid.Contains(c) || c == ' ')
                sb.Append('_');
            else
                sb.Append(c);
        }
        string cleaned = Regex.Replace(sb.ToString(), "_+", "_").Trim('_');
        if (cleaned.Length > 42) cleaned = cleaned[..42].TrimEnd('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "snapshot" : cleaned;
    }
}

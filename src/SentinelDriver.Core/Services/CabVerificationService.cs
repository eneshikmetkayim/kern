using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class CabVerificationService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly UpdateCatalogService _catalog;

    private static readonly string[] IntelNpuTrapKeywords =
    {
        "OVWrapN", "Intel_NPU", "Intel(R) AI Boost", "INTC_NPU", "vpu_driver"
    };

    public CabVerificationService(UpdateCatalogService catalog, HttpClient? httpClient = null)
    {
        _catalog = catalog;
        _ownsHttpClient = httpClient == null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    public async Task<CabVerificationResult> DownloadAndVerifyAsync(
        InstalledDriver device,
        CatalogCandidate candidate,
        string cpuVendor = "AMD",
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        SentinelPaths.EnsureDirectories();

        var urls = candidate.DownloadUrls;
        string expectedSha1 = candidate.PrimarySha1;

        if (urls.Count == 0)
        {
            statusProgress?.Report("Katalog indirme bağlantısı alınıyor...");
            (urls, expectedSha1) = await _catalog.FetchDownloadUrlsAsync(candidate.UpdateId, ct).ConfigureAwait(false);
        }

        if (urls.Count == 0)
        {
            return new CabVerificationResult
            {
                IsVerified = false,
                FailureReason = "Microsoft Update Catalog indirme URL'si alınamadı."
            };
        }

        string packageDir = Path.Combine(SentinelPaths.DownloadCacheDir, candidate.UpdateId);
        string extractDir = Path.Combine(packageDir, "extracted");
        Directory.CreateDirectory(packageDir);
        if (Directory.Exists(extractDir))
            Directory.Delete(extractDir, recursive: true);
        Directory.CreateDirectory(extractDir);

        string cabUrl = urls[0];
        string fileName = Path.GetFileName(new Uri(cabUrl).LocalPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = $"{candidate.UpdateId}.cab";
        string cabPath = Path.Combine(packageDir, fileName);

        // 1. Download .cab
        statusProgress?.Report($"Paket indiriliyor: {fileName}...");
        using (var resp = await _http.GetAsync(cabUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = new FileStream(cabPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
        }

        // 2. Verify SHA-1 against catalog URL hash
        statusProgress?.Report("SHA-1 bütünlük doğrulaması yapılıyor...");
        string actualSha1 = ComputeFileSha1(cabPath);
        bool sha1Matched = string.IsNullOrWhiteSpace(expectedSha1) ||
                           actualSha1.Equals(expectedSha1, StringComparison.OrdinalIgnoreCase);

        if (!sha1Matched)
        {
            return new CabVerificationResult
            {
                IsVerified = false,
                CabPath = cabPath,
                ExpectedSha1 = expectedSha1,
                ActualSha1 = actualSha1,
                Sha1Matched = false,
                FailureReason = $"SHA-1 uyuşmazlığı! Beklenen: {expectedSha1}, Gerçek: {actualSha1}"
            };
        }

        // 3. Extract .cab via expand.exe
        statusProgress?.Report("CAB arşivi çıkarılıyor (expand.exe)...");
        bool expanded = await ExpandCabAsync(cabPath, extractDir, ct).ConfigureAwait(false);
        if (!expanded)
        {
            return new CabVerificationResult
            {
                IsVerified = false,
                CabPath = cabPath,
                ExtractedDirectory = extractDir,
                ExpectedSha1 = expectedSha1,
                ActualSha1 = actualSha1,
                Sha1Matched = true,
                FailureReason = "expand.exe ile CAB arşivi açılamadı."
            };
        }

        // 4. Verify WHCP / Authenticode digital signatures on all .cat files via wintrust.dll
        statusProgress?.Report("Microsoft WHCP (.cat) dijital imzaları doğrulanıyor...");
        var catFiles = Directory.GetFiles(extractDir, "*.cat", SearchOption.AllDirectories);
        var sigDetails = new List<string>();
        bool allSigsValid = catFiles.Length > 0;

        foreach (var cat in catFiles)
        {
            var (valid, subject, err) = VerifyFileTrust(cat);
            sigDetails.Add($"{Path.GetFileName(cat)}: {(valid ? $"GEÇERLİ ({subject})" : $"GEÇERSİZ ({err})")}");
            if (!valid)
                allSigsValid = false;
        }

        if (!allSigsValid)
        {
            return new CabVerificationResult
            {
                IsVerified = false,
                CabPath = cabPath,
                ExtractedDirectory = extractDir,
                ExpectedSha1 = expectedSha1,
                ActualSha1 = actualSha1,
                Sha1Matched = true,
                CatFilesFound = catFiles.Length,
                AllSignaturesValid = false,
                SignatureDetails = sigDetails,
                FailureReason = catFiles.Length == 0
                    ? "Paket içinde imzalı .cat katalog dosyası bulunamadı."
                    : "Bir veya daha fazla .cat dosyasının dijital imzası doğrulanamadı."
            };
        }

        // 5. Deep .inf verification: ensure exact local HardwareId/MatchingId actually exists inside .inf
        statusProgress?.Report("Derin .inf Hardware ID eşleşmesi doğrulanıyor...");
        var allInfFiles = Directory.GetFiles(extractDir, "*.inf", SearchOption.AllDirectories);
        var matchedInfs = new List<string>();
        string matchedHwid = string.Empty;
        string? trapReason = null;

        int hostOsBuild = Environment.OSVersion.Version.Build;
        foreach (var infFile in allInfFiles)
        {
            string infText = await File.ReadAllTextAsync(infFile, ct).ConfigureAwait(false);
            var (matched, hwid, rejection) = VerifyInfContentForDevice(infText, device, cpuVendor, hostOsBuild);
            if (!string.IsNullOrWhiteSpace(rejection))
                trapReason ??= rejection;
            if (matched)
            {
                matchedInfs.Add(infFile);
                if (string.IsNullOrWhiteSpace(matchedHwid))
                    matchedHwid = hwid;
            }
        }

        if (matchedInfs.Count == 0)
        {
            return new CabVerificationResult
            {
                IsVerified = false,
                CabPath = cabPath,
                ExtractedDirectory = extractDir,
                ExpectedSha1 = expectedSha1,
                ActualSha1 = actualSha1,
                Sha1Matched = true,
                CatFilesFound = catFiles.Length,
                AllSignaturesValid = true,
                SignatureDetails = sigDetails,
                AllInfFiles = allInfFiles,
                MatchedInfFiles = Array.Empty<string>(),
                FailureReason = trapReason ?? "İndirilen paketteki hiçbir .inf dosyası yerel aygıtın Hardware ID / MatchingDeviceId değerini içermiyor."
            };
        }

        return new CabVerificationResult
        {
            IsVerified = true,
            CabPath = cabPath,
            ExtractedDirectory = extractDir,
            ExpectedSha1 = expectedSha1,
            ActualSha1 = actualSha1,
            Sha1Matched = true,
            CatFilesFound = catFiles.Length,
            AllSignaturesValid = true,
            SignatureDetails = sigDetails,
            AllInfFiles = allInfFiles,
            MatchedInfFiles = matchedInfs,
            MatchedHardwareId = matchedHwid
        };
    }

    /// <summary>
    /// Deep static .inf parser &amp; verifier:
    /// Checks [Version] (rejecting misclassified Class=Extension), [Manufacturer] -> [Models(.NTamd64...)]
    /// including TargetOSVersion minimum build checks, exact local HardwareId/MatchingDeviceId presence,
    /// and rejects traps such as Synaptics 19.6.45.13 missing SYNA32FB or Intel-NPU OVWrapN packages on AMD CPUs.
    /// </summary>
    public static (bool IsMatch, string MatchedHwid, string? RejectionReason) VerifyInfContentForDevice(
        string infContent,
        InstalledDriver device,
        string cpuVendor = "AMD",
        int localOsBuild = 26300)
    {
        if (string.IsNullOrWhiteSpace(infContent))
            return (false, "", "INF dosyası boş.");

        // Guard 1: Intel-NPU trap on AMD CPU systems (e.g., OVWrapN)
        if (cpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var keyword in IntelNpuTrapKeywords)
            {
                if (infContent.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "", $"AMD sistem güvenliği: INF içinde Intel NPU/özel bileşeni ({keyword}) tespit edildi — kurulum engellendi.");
                }
            }
        }

        // Parse INI-style sections
        var sections = ParseInfSections(infContent);

        // Guard 2: Reject Extension INF packages masquerading as base drivers (Class=Extension in [Version])
        if (sections.TryGetValue("Version", out var verLines))
        {
            foreach (var line in verLines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim().Trim('"');
                if (key.Equals("Class", StringComparison.OrdinalIgnoreCase) &&
                    val.Equals("Extension", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "", "INF dosyası Class=Extension paketi — temel sürücü kurulumu engellendi.");
                }
            }
        }

        // Identify target models sections from [Manufacturer]
        var modelSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sections.TryGetValue("Manufacturer", out var mfgLines))
        {
            foreach (var line in mfgLines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string rhs = line[(eq + 1)..].Trim();
                var parts = rhs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 0) continue;

                string baseModelSection = parts[0];
                if (parts.Length == 1)
                {
                    modelSections.Add(baseModelSection);
                }
                else
                {
                    for (int i = 1; i < parts.Length; i++)
                    {
                        string decorator = parts[i];
                        // Only accept AMD64 or architecture-neutral decorators (reject NTarm64, NTx86)
                        if (decorator.Contains("arm64", StringComparison.OrdinalIgnoreCase) ||
                            decorator.Contains("x86", StringComparison.OrdinalIgnoreCase))
                            continue;
                        // Respect TargetOSVersion minimum build (e.g., NTamd64.10.0.1..29000 > localOsBuild)
                        if (!IsDecoratorCompatibleWithBuild(decorator, localOsBuild))
                            continue;
                        modelSections.Add($"{baseModelSection}.{decorator}");
                    }
                    // Also allow undecorated fallback if present
                    modelSections.Add(baseModelSection);
                }
            }
        }

        // Extract all hardware IDs declared in valid AMD64/neutral model sections
        var infHwids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var secName in modelSections)
        {
            if (!sections.TryGetValue(secName, out var lines)) continue;
            foreach (var line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string rhs = line[(eq + 1)..].Trim();
                // Format: InstallSection, HardwareId [, CompatibleId...]
                var tokens = rhs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = 1; i < tokens.Length; i++)
                {
                    string hwid = tokens[i].Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(hwid))
                        infHwids.Add(hwid);
                }
            }
        }

        // Fallback scan ONLY if INF lacked a standard [Manufacturer] section: never bypass arch/build filtering!
        if (infHwids.Count == 0 && !sections.ContainsKey("Manufacturer"))
        {
            foreach (var (secName, lines) in sections)
            {
                if (secName.Equals("Strings", StringComparison.OrdinalIgnoreCase) ||
                    secName.Equals("Version", StringComparison.OrdinalIgnoreCase) ||
                    secName.Contains("arm64", StringComparison.OrdinalIgnoreCase) ||
                    secName.Contains("x86", StringComparison.OrdinalIgnoreCase) ||
                    !IsDecoratorCompatibleWithBuild(secName, localOsBuild))
                    continue;

                foreach (var line in lines)
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    var tokens = line[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (int i = 1; i < tokens.Length; i++)
                    {
                        string tok = tokens[i].Trim().Trim('"');
                        if (tok.Contains('\\'))
                            infHwids.Add(tok);
                    }
                }
            }
        }

        // Check exact local HardwareIds and MatchingDeviceId
        var localTargets = new List<string>();
        if (!string.IsNullOrWhiteSpace(device.MatchingDeviceId))
            localTargets.Add(device.MatchingDeviceId);
        localTargets.AddRange(device.HardwareIds);

        foreach (var target in localTargets)
        {
            if (infHwids.Contains(target))
                return (true, target, null);

            // Also allow matching without &REV_xx if INF declares the base HWID
            string targetNoRev = Regex.Replace(target, @"&REV_[0-9A-F]{2}", "", RegexOptions.IgnoreCase);
            if (infHwids.Contains(targetNoRev))
                return (true, targetNoRev, null);
        }

        // Check non-broad CompatibleIds only if device has explicit ACPI/HID/SWC compatible ID
        foreach (var compat in device.CompatibleIds)
        {
            if (compat.StartsWith("PCI\\CC_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (infHwids.Contains(compat))
                return (true, compat, null);
        }

        string targetPreview = localTargets.Count > 0
            ? string.Join(", ", localTargets.Distinct(StringComparer.OrdinalIgnoreCase).Take(3))
            : "Bilinmiyor";
        return (false, "", $"INF dosyası yerel donanım kimliğini ({targetPreview}) içermiyor.");
    }

    public static bool IsDecoratorCompatibleWithBuild(string decorator, int localOsBuild)
    {
        if (string.IsNullOrWhiteSpace(decorator) || localOsBuild <= 0)
            return true;

        // Format: NTamd64[.OSMajor[.OSMinor[.ProductType[.SuiteMask[.BuildNumber]]]]]
        // e.g. NTamd64.10.0.1..22621 or NTamd64.10.0...28000
        var parts = decorator.Split('.');
        if (parts.Length >= 6 && int.TryParse(parts[5], out int minBuild) && minBuild > localOsBuild)
            return false;

        return true;
    }

    private static Dictionary<string, List<string>> ParseInfSections(string infContent)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string currentSection = string.Empty;

        foreach (var rawLine in infContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            // Strip ; comments outside quotes
            string line = StripInfComment(rawLine).Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                currentSection = line[1..^1].Trim();
                if (!result.ContainsKey(currentSection))
                    result[currentSection] = new List<string>();
            }
            else if (!string.IsNullOrEmpty(currentSection))
            {
                result[currentSection].Add(line);
            }
        }

        return result;
    }

    private static string StripInfComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQuotes = !inQuotes;
            else if (line[i] == ';' && !inQuotes) return line[..i];
        }
        return line;
    }

    public static string ComputeFileSha1(string path)
    {
        using var fs = File.OpenRead(path);
        byte[] hash = SHA1.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task<bool> ExpandCabAsync(string cabPath, string extractDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "expand.exe",
            Arguments = $"\"{cabPath}\" -F:* \"{extractDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return false;
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return proc.ExitCode == 0;
    }

    #region Native WinVerifyTrust (wintrust.dll)

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    public static (bool IsValid, string SignerSubject, string ErrorText) VerifyFileTrust(string filePath)
    {
        if (!File.Exists(filePath))
            return (false, "", "Dosya bulunamadı");

        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePath,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPtr,
                dwStateAction = WTD_STATEACTION_VERIFY
            };

            Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            int hr = WinVerifyTrust(IntPtr.Zero, ref action, ref data);

            // Close state handle cleanly
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);

            string subject = string.Empty;
            try
            {
#pragma warning disable SYSLIB0057
                using var baseCert = X509Certificate.CreateFromSignedFile(filePath);
                using var cert = new X509Certificate2(baseCert);
#pragma warning restore SYSLIB0057
                subject = cert.GetNameInfo(X509NameType.SimpleName, false) ?? cert.Subject;
            }
            catch { }

            if (hr == 0)
                return (true, string.IsNullOrWhiteSpace(subject) ? "Microsoft WHCP Trusted" : subject, "");

            return (false, subject, $"WinVerifyTrust HRESULT 0x{hr:X8}");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    #endregion
}

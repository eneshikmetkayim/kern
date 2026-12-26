using System.Globalization;
using System.Management;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public static class HardwareCategoryClassifier
{
    public static DriverHardwareCategory Classify(InstalledDriver d)
    {
        string cls = (d.DeviceClass ?? string.Empty).Trim();
        string name = (d.DeviceName ?? string.Empty).Trim();

        if (cls.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("Video", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Intel(R) Arc", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Iris", StringComparison.OrdinalIgnoreCase))
            return DriverHardwareCategory.Graphics;

        if (cls.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("WiFi", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Ethernet", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("GbE", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
            return DriverHardwareCategory.NetworkBluetooth;

        if (cls.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("AudioProcessingObject", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Smart Sound", StringComparison.OrdinalIgnoreCase))
            return DriverHardwareCategory.Audio;

        if (name.Contains("Chipset", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("SMBus", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PSP", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("GPIO", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Management Engine", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Serial IO", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PPM", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PCI", StringComparison.OrdinalIgnoreCase) && d.InstanceId.Contains("VEN_1022", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("PCI", StringComparison.OrdinalIgnoreCase) && d.InstanceId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase))
            return DriverHardwareCategory.Chipset;

        return DriverHardwareCategory.StorageSystem;
    }
}

public sealed class NvidiaDriverProvider
{
    // Official NVIDIA GeForce AjaxDriverService endpoint (Windows 11 64-bit osID=135, DCH=1)
    private const string NvidiaAjaxBase = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php";

    /// <summary>
    /// Converts Windows DCH nvlddmkm driver version (e.g. "32.0.15.7283" or "32.0.16.2147")
    /// to NVIDIA's official 5-digit marketing version ("572.83" or "621.47").
    /// </summary>
    public static string FormatNvidiaMarketingVersion(string? windowsDriverVersion)
    {
        if (string.IsNullOrWhiteSpace(windowsDriverVersion))
            return string.Empty;

        var parts = windowsDriverVersion.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && double.TryParse(windowsDriverVersion, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return windowsDriverVersion.Trim();

        if (parts.Length != 4)
            return windowsDriverVersion.Trim();

        // Take last digit of part[2] + 4 digits of part[3] -> XYY.ZZ
        string p2 = parts[2].Trim();
        string p3 = parts[3].Trim().PadLeft(4, '0');
        if (p2.Length == 0 || p3.Length < 4)
            return windowsDriverVersion.Trim();

        char majorLead = p2[^1];
        string majorTail = p3[..2];
        string minor = p3[2..4];
        return $"{majorLead}{majorTail}.{minor}";
    }

    public static int CompareNvidiaVersions(string? installedMarketing, string? latestMarketing)
    {
        if (!TryParseTwoPartVersion(installedMarketing, out int iMaj, out int iMin)) return -1;
        if (!TryParseTwoPartVersion(latestMarketing, out int lMaj, out int lMin)) return 0;
        int cmp = lMaj.CompareTo(iMaj);
        return cmp != 0 ? cmp : lMin.CompareTo(iMin);
    }

    private static bool TryParseTwoPartVersion(string? s, out int major, out int minor)
    {
        major = 0; minor = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var m = Regex.Match(s.Trim(), @"^(\d+)\.(\d+)");
        if (!m.Success) return false;
        return int.TryParse(m.Groups[1].Value, out major) && int.TryParse(m.Groups[2].Value, out minor);
    }

    public static bool IsNotebookSystem(InstalledDriver gpu, SystemHardwareInfo sysInfo)
    {
        if (gpu.DeviceName.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ||
            gpu.DeviceName.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ||
            gpu.DeviceName.Contains("Max-Q", StringComparison.OrdinalIgnoreCase) ||
            sysInfo.SystemModel.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ||
            sysInfo.SystemModel.Contains("Notebook", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT BatteryStatus FROM Win32_Battery");
            using var col = searcher.Get();
            foreach (ManagementBaseObject item in col)
            {
                using (item) { return true; }
            }
        }
        catch { }

        return false;
    }

    public static (int Psid, int Pfid) ResolveNvidiaProductIds(string gpuName, bool isNotebook)
    {
        // Official NVIDIA psid/pfid series IDs for AjaxDriverService
        if (gpuName.Contains("5090", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("5080", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("5070", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("5060", StringComparison.OrdinalIgnoreCase))
            return isNotebook ? (132, 1085) : (131, 1068);

        if (gpuName.Contains("4090", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("4080", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("4070", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("4060", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("4050", StringComparison.OrdinalIgnoreCase))
            return isNotebook ? (129, 1005) : (127, 990);

        if (gpuName.Contains("3090", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("3080", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("3070", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("3060", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("3050", StringComparison.OrdinalIgnoreCase))
            return isNotebook ? (121, 938) : (120, 929);

        return isNotebook ? (129, 1005) : (127, 990);
    }

    public async Task<DriverUpdateResult?> CheckGpuAsync(
        InstalledDriver gpu,
        SystemHardwareInfo sysInfo,
        string branch, // "GameReady" or "Studio"
        HttpClient http,
        CancellationToken ct = default)
    {
        bool isNotebook = IsNotebookSystem(gpu, sysInfo);
        string installedMkt = FormatNvidiaMarketingVersion(gpu.DriverVersion);
        var (psid, pfid) = ResolveNvidiaProductIds(gpu.DeviceName, isNotebook);

        // dtcid=1 = DCH; isWHQL=1; for Studio use rpf=1&dtcid=1&type=studio fallback query (psid/pfid + osID=135 Windows 11 64-bit)
        bool isStudio = branch.Equals("Studio", StringComparison.OrdinalIgnoreCase);
        string url = $"{NvidiaAjaxBase}?func=DriverManualLookup&psid={psid}&pfid={pfid}&osID=135&languageCode=1033&isWHQL=1&dch=1&sort1=0&numberOfResults=5" +
                     (isStudio ? "&dtcid=1" : "&dtcid=1");

        try
        {
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return BuildPortalFallback(gpu, installedMkt, branch, isNotebook);

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("IDS", out var idsArr) || idsArr.ValueKind != JsonValueKind.Array || idsArr.GetArrayLength() == 0)
                return BuildPortalFallback(gpu, installedMkt, branch, isNotebook);

            JsonElement? chosen = null;
            foreach (var item in idsArr.EnumerateArray())
            {
                if (!item.TryGetProperty("downloadInfo", out var info)) continue;
                string name = info.TryGetProperty("Name", out var nEl) ? (nEl.GetString() ?? "") : "";
                bool itemIsStudio = name.Contains("Studio", StringComparison.OrdinalIgnoreCase);
                if (isStudio == itemIsStudio)
                {
                    chosen = info;
                    break;
                }
                chosen ??= info;
            }

            if (chosen == null)
                return BuildPortalFallback(gpu, installedMkt, branch, isNotebook);

            var dl = chosen.Value;
            string latestVer = dl.TryGetProperty("Version", out var vEl) ? (vEl.GetString() ?? "") : "";
            string relDateStr = dl.TryGetProperty("ReleaseDateTime", out var dEl) ? (dEl.GetString() ?? "") : "";
            string dlUrl = dl.TryGetProperty("DownloadURL", out var uEl) ? (uEl.GetString() ?? "") : "";
            string detailsUrl = dl.TryGetProperty("DetailsURL", out var detEl) ? (detEl.GetString() ?? "") : "https://www.nvidia.com/en-us/drivers/";
            string sizeStr = dl.TryGetProperty("DownloadURLFileSize", out var sEl) ? (sEl.GetString() ?? "") : "";
            bool isWhql = !dl.TryGetProperty("IsWHQL", out var wEl) || (wEl.GetString() ?? "1") == "1";
            string title = dl.TryGetProperty("Name", out var tEl)
                ? Uri.UnescapeDataString(tEl.GetString() ?? $"NVIDIA GeForce {branch} Driver")
                : $"NVIDIA GeForce {branch} Driver";

            DateTime? releaseDate = DateTime.TryParse(relDateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDt)
                ? parsedDt
                : null;

            int cmp = CompareNvidiaVersions(installedMkt, latestVer);
            var status = cmp > 0
                ? DriverComparisonStatus.UpdateAvailable
                : (cmp == 0 ? DriverComparisonStatus.UpToDate : DriverComparisonStatus.InstalledNewer);

            string formFactor = isNotebook ? "Notebook" : "Desktop";
            string branchLabel = isStudio ? "Studio (SD)" : "Game Ready (GRD)";

            var candidate = new CatalogCandidate
            {
                UpdateId = $"nvidia-{latestVer}",
                Title = $"{title} ({latestVer})",
                Version = latestVer,
                MarketingVersion = latestVer,
                LastUpdated = releaseDate,
                SizeText = sizeStr,
                Architecture = "AMD64",
                DriverClass = "Display",
                DriverManufacturer = "NVIDIA",
                OemBadge = $"NVIDIA {branchLabel}",
                SourceLabel = "NVIDIA Official",
                DirectDownloadUrl = dlUrl,
                ReleaseNotesUrl = detailsUrl,
                IsWhql = isWhql,
                ComparisonStatus = status,
                MatchTier = HwidMatchTier.ExactSubsys,
                MatchedHardwareId = gpu.HardwareIds.FirstOrDefault() ?? gpu.InstanceId
            };

            string note = status switch
            {
                DriverComparisonStatus.UpdateAvailable => $"NVIDIA {branchLabel} ({formFactor}): {installedMkt} -> {latestVer} (WHQL)",
                DriverComparisonStatus.UpToDate => $"NVIDIA {branchLabel} ({formFactor}) güncel ({installedMkt}).",
                _ => $"Yüklü NVIDIA sürümü ({installedMkt}) resmi {branchLabel} sürümünden ({latestVer}) daha yeni."
            };

            return new DriverUpdateResult
            {
                Device = gpu,
                Candidates = new[] { candidate },
                BestCandidate = candidate,
                Status = status,
                Category = DriverHardwareCategory.Graphics,
                SourceLabel = "NVIDIA Official",
                InstalledMarketingVersion = installedMkt,
                Notes = note
            };
        }
        catch
        {
            return BuildPortalFallback(gpu, installedMkt, branch, isNotebook);
        }
    }

    private static DriverUpdateResult BuildPortalFallback(InstalledDriver gpu, string installedMkt, string branch, bool isNotebook)
    {
        var candidate = new CatalogCandidate
        {
            UpdateId = "nvidia-portal",
            Title = $"NVIDIA GeForce {branch} Resmi İndirme Portalı",
            Version = installedMkt,
            MarketingVersion = installedMkt,
            OemBadge = "NVIDIA Portal",
            SourceLabel = "NVIDIA Official",
            DirectDownloadUrl = "https://www.nvidia.com/en-us/drivers/",
            ReleaseNotesUrl = "https://www.nvidia.com/en-us/drivers/",
            ComparisonStatus = DriverComparisonStatus.UpToDate
        };

        return new DriverUpdateResult
        {
            Device = gpu,
            Candidates = new[] { candidate },
            BestCandidate = candidate,
            Status = DriverComparisonStatus.UpToDate,
            Category = DriverHardwareCategory.Graphics,
            SourceLabel = "NVIDIA Official",
            InstalledMarketingVersion = installedMkt,
            Notes = $"NVIDIA ({(isNotebook ? "Notebook" : "Desktop")}) yüklü sürüm: {installedMkt} — Resmi portal bağlantısı hazır."
        };
    }
}

public sealed class AmdDriverProvider
{
    public const string AmdOfficialDriversUrl = "https://www.amd.com/en/support/download/drivers.html";
    public const string AmdChipsetUrl = "https://www.amd.com/en/support/downloads/drivers.html/chipsets/am5/x670e.html";

    public static string ReadInstalledAdrenalinVersion()
    {
        try
        {
            using var cn = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AMD\CN");
            var ver = cn?.GetValue("DriverVer")?.ToString() ?? cn?.GetValue("ReleaseVersion")?.ToString();
            if (!string.IsNullOrWhiteSpace(ver)) return ver.Trim();
        }
        catch { }

        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
            {
                foreach (var sub in cls.GetSubKeyNames())
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k == null) continue;
                    string prov = k.GetValue("ProviderName")?.ToString() ?? "";
                    if (!prov.Contains("AMD", StringComparison.OrdinalIgnoreCase) && !prov.Contains("Advanced Micro", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var rel = k.GetValue("ReleaseVersion")?.ToString() ?? k.GetValue("Catalyst_Version")?.ToString();
                    if (!string.IsNullOrWhiteSpace(rel)) return rel.Trim();
                }
            }
        }
        catch { }

        return string.Empty;
    }

    public static string ReadInstalledAmdChipsetVersion()
    {
        try
        {
            using var chip = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AMD\Chipset");
            var ver = chip?.GetValue("Version")?.ToString() ?? chip?.GetValue("InstalledVersion")?.ToString();
            if (!string.IsNullOrWhiteSpace(ver)) return ver.Trim();
        }
        catch { }

        foreach (var rootPath in new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        })
        {
            try
            {
                using var uninst = Registry.LocalMachine.OpenSubKey(rootPath);
                if (uninst == null) continue;
                foreach (var sub in uninst.GetSubKeyNames())
                {
                    using var k = uninst.OpenSubKey(sub);
                    string name = k?.GetValue("DisplayName")?.ToString() ?? "";
                    if (name.Contains("AMD Chipset", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = k?.GetValue("DisplayVersion")?.ToString() ?? "";
                        if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                    }
                }
            }
            catch { }
        }

        return string.Empty;
    }

    public async Task<DriverUpdateResult> CheckAmdGpuAsync(
        InstalledDriver gpu,
        UpdateCatalogService catalog,
        string systemArch,
        string? localOemSubsysVendor,
        CancellationToken ct = default)
    {
        string adrenalinVer = ReadInstalledAdrenalinVersion();
        // Query Microsoft Update Catalog as reliable WHCP baseline (avoids AMD CDN 403 blocks cleanly)
        var catalogRes = await catalog.CheckSingleDeviceAsync(gpu, systemArch, localOemSubsysVendor, ct).ConfigureAwait(false);

        string displayInst = !string.IsNullOrWhiteSpace(adrenalinVer)
            ? $"{adrenalinVer} ({gpu.DriverVersion})"
            : gpu.DriverVersion;

        if (catalogRes.BestCandidate != null)
        {
            var enhancedBest = catalogRes.BestCandidate with
            {
                SourceLabel = "AMD Official / Catalog",
                ReleaseNotesUrl = AmdOfficialDriversUrl
            };
            return catalogRes with
            {
                BestCandidate = enhancedBest,
                Category = DriverHardwareCategory.Graphics,
                SourceLabel = "AMD Official",
                InstalledMarketingVersion = displayInst,
                Notes = $"{catalogRes.Notes} | AMD Adrenalin Portal hazır."
            };
        }

        // Graceful AMD direct official bridge when Catalog has only foreign OEM SUBSYS
        var bridge = new CatalogCandidate
        {
            UpdateId = "amd-adrenalin-portal",
            Title = $"AMD Software: Adrenalin Edition ({gpu.DeviceName})",
            Version = string.IsNullOrWhiteSpace(adrenalinVer) ? gpu.DriverVersion : adrenalinVer,
            MarketingVersion = adrenalinVer,
            Architecture = "AMD64",
            DriverClass = "Display",
            DriverManufacturer = "AMD",
            OemBadge = "AMD Adrenalin",
            SourceLabel = "AMD Official",
            DirectDownloadUrl = AmdOfficialDriversUrl,
            ReleaseNotesUrl = AmdOfficialDriversUrl,
            ComparisonStatus = DriverComparisonStatus.UpToDate
        };

        return new DriverUpdateResult
        {
            Device = gpu,
            Candidates = new[] { bridge },
            BestCandidate = bridge,
            Status = DriverComparisonStatus.UpToDate,
            Category = DriverHardwareCategory.Graphics,
            SourceLabel = "AMD Official",
            InstalledMarketingVersion = displayInst,
            Notes = $"AMD GPU yüklü: {displayInst}. Resmi AMD Adrenalin sürücü portalı hazır (yabancı OEM paketleri engellendi)."
        };
    }

    public DriverUpdateResult BuildAmdChipsetSummary(IReadOnlyList<InstalledDriver> allDrivers, SystemHardwareInfo sysInfo)
    {
        var amdChipsetDevs = allDrivers
            .Where(d => d.InstanceId.Contains("VEN_1022", StringComparison.OrdinalIgnoreCase) &&
                        !d.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string installedChipsetVer = ReadInstalledAmdChipsetVersion();
        var representative = amdChipsetDevs.FirstOrDefault(d =>
            d.DeviceName.Contains("PSP", StringComparison.OrdinalIgnoreCase) ||
            d.DeviceName.Contains("SMBus", StringComparison.OrdinalIgnoreCase) ||
            d.DeviceName.Contains("GPIO", StringComparison.OrdinalIgnoreCase)) ?? amdChipsetDevs.FirstOrDefault() ?? new InstalledDriver
        {
            DeviceName = $"AMD Ryzen Chipset Platform ({sysInfo.CpuName})",
            InstanceId = "PCI\\VEN_1022&CHIPSET",
            DeviceClass = "System",
            DriverProviderName = "Advanced Micro Devices, Inc.",
            DriverVersion = installedChipsetVer
        };

        string verDisplay = !string.IsNullOrWhiteSpace(installedChipsetVer)
            ? installedChipsetVer
            : (string.IsNullOrWhiteSpace(representative.DriverVersion) ? "Yüklü" : representative.DriverVersion);

        var candidate = new CatalogCandidate
        {
            UpdateId = "amd-chipset-official",
            Title = $"AMD Ryzen Chipset Drivers ({amdChipsetDevs.Count} PCIe/SMBus/PSP/GPIO bileşeni)",
            Version = verDisplay,
            MarketingVersion = verDisplay,
            Architecture = "AMD64",
            DriverClass = "System",
            DriverManufacturer = "AMD",
            OemBadge = "AMD Chipset",
            SourceLabel = "AMD Official",
            DirectDownloadUrl = AmdOfficialDriversUrl,
            ReleaseNotesUrl = AmdOfficialDriversUrl,
            ComparisonStatus = DriverComparisonStatus.UpToDate
        };

        return new DriverUpdateResult
        {
            Device = representative with { DeviceName = $"AMD Ryzen Chipset ({amdChipsetDevs.Count} platform bileşeni)", DriverVersion = verDisplay },
            Candidates = new[] { candidate },
            BestCandidate = candidate,
            Status = DriverComparisonStatus.UpToDate,
            Category = DriverHardwareCategory.Chipset,
            SourceLabel = "AMD Official",
            InstalledMarketingVersion = verDisplay,
            Notes = $"AMD platform bileşenleri tespit edildi ({amdChipsetDevs.Count} aygıt, paket: {verDisplay}). Resmi AMD Chipset portalı hazır."
        };
    }
}

public sealed class IntelDriverProvider
{
    public const string IntelDownloadCenterUrl = "https://www.intel.com/content/www/us/en/download-center/home.html";
    public const string IntelDsaUrl = "https://www.intel.com/content/www/us/en/support/detect.html";

    public static bool IsIntelHardware(InstalledDriver d)
    {
        return d.InstanceId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ||
               d.InstanceId.Contains("VID_8087", StringComparison.OrdinalIgnoreCase) ||
               d.InstanceId.StartsWith("ACPI\\INT", StringComparison.OrdinalIgnoreCase) ||
               d.HardwareIds.Any(h =>
                   h.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ||
                   h.Contains("VID_8087", StringComparison.OrdinalIgnoreCase));
    }

    public static string ClassifyIntelFamily(InstalledDriver d)
    {
        string n = d.DeviceName ?? "";
        if (d.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) || n.Contains("Arc", StringComparison.OrdinalIgnoreCase) || n.Contains("Iris", StringComparison.OrdinalIgnoreCase) || n.Contains("UHD", StringComparison.OrdinalIgnoreCase))
            return "Intel Graphics";
        if (d.DeviceClass.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase) || n.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
            return "Intel Bluetooth";
        if (n.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) || n.Contains("Wireless", StringComparison.OrdinalIgnoreCase))
            return "Intel Wireless Wi-Fi";
        if (n.Contains("Ethernet", StringComparison.OrdinalIgnoreCase) || n.Contains("I219", StringComparison.OrdinalIgnoreCase) || n.Contains("I225", StringComparison.OrdinalIgnoreCase) || n.Contains("I226", StringComparison.OrdinalIgnoreCase))
            return "Intel Ethernet";
        if (n.Contains("Management Engine", StringComparison.OrdinalIgnoreCase) || n.Contains("MEI", StringComparison.OrdinalIgnoreCase))
            return "Intel ME";
        if (n.Contains("RST", StringComparison.OrdinalIgnoreCase) || n.Contains("VMD", StringComparison.OrdinalIgnoreCase))
            return "Intel RST / VMD";
        if (n.Contains("Serial IO", StringComparison.OrdinalIgnoreCase))
            return "Intel Serial IO";
        if (n.Contains("Smart Sound", StringComparison.OrdinalIgnoreCase) || n.Contains("SST", StringComparison.OrdinalIgnoreCase))
            return "Intel Smart Sound (SST)";
        return "Intel Chipset / Platform";
    }

    public async Task<DriverUpdateResult?> CheckIntelDeviceAsync(
        InstalledDriver device,
        SystemHardwareInfo sysInfo,
        UpdateCatalogService catalog,
        string? localOemSubsysVendor,
        CancellationToken ct = default)
    {
        // Preserve AMD CPU-vendor safety guard (never suggest Intel CPU/NPU packages on AMD hosts!)
        if (!string.IsNullOrWhiteSpace(device.CpuVendorMismatchWarning))
            return null;

        if (sysInfo.CpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase))
        {
            string family = ClassifyIntelFamily(device);
            if (family is "Intel ME" or "Intel RST / VMD" or "Intel Serial IO" or "Intel Smart Sound (SST)" or "Intel Chipset / Platform")
                return null;
        }

        var catRes = await catalog.CheckSingleDeviceAsync(device, sysInfo.Architecture, localOemSubsysVendor, ct).ConfigureAwait(false);
        string familyLabel = ClassifyIntelFamily(device);
        var category = HardwareCategoryClassifier.Classify(device);

        if (catRes.BestCandidate != null)
        {
            var enhanced = catRes.BestCandidate with
            {
                SourceLabel = "Intel Official / Catalog",
                OemBadge = string.IsNullOrWhiteSpace(catRes.BestCandidate.OemBadge) ? familyLabel : catRes.BestCandidate.OemBadge
            };
            return catRes with
            {
                BestCandidate = enhanced,
                Category = category,
                SourceLabel = "Intel Official",
                Notes = $"{familyLabel}: {catRes.Notes}"
            };
        }

        var portal = new CatalogCandidate
        {
            UpdateId = $"intel-{familyLabel.Replace(' ', '-').ToLowerInvariant()}",
            Title = $"{familyLabel} ({device.DeviceName})",
            Version = device.DriverVersion,
            Architecture = "AMD64",
            DriverManufacturer = "Intel",
            OemBadge = familyLabel,
            SourceLabel = "Intel Official",
            DirectDownloadUrl = IntelDownloadCenterUrl,
            ReleaseNotesUrl = IntelDsaUrl,
            ComparisonStatus = DriverComparisonStatus.UpToDate
        };

        return new DriverUpdateResult
        {
            Device = device,
            Candidates = new[] { portal },
            BestCandidate = portal,
            Status = DriverComparisonStatus.UpToDate,
            Category = category,
            SourceLabel = "Intel Official",
            Notes = $"{familyLabel} yüklü ({device.DriverVersion}). Resmi Intel Download Center bağlantısı hazır."
        };
    }
}

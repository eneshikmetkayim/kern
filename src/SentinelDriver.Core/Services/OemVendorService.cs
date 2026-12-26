using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public interface IOemProvider
{
    string VendorKey { get; }
    string DisplayName { get; }
    bool Matches(string manufacturer, string baseBoardManufacturer, string model);
    Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct);
}

public sealed class OemVendorService : IDisposable
{
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex TrailingWildcardMaskRegex = new(@"(?<=[A-Za-z0-9\-])x{2,}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly IReadOnlyList<IOemProvider> _providers;

    public OemVendorService(HttpClient? httpClient = null)
    {
        _ownsHttpClient = httpClient == null;
        _http = httpClient ?? CreateHttpClient();
        _providers = new IOemProvider[]
        {
            new AsusOemProvider(),
            new MsiOemProvider(),
            new HpOemProvider(),
            new LenovoOemProvider(),
            new GigabyteOemProvider(),
            new AsrockOemProvider(),
            new DellOemProvider()
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    public IReadOnlyList<string> SupportedVendors => _providers.Select(p => p.DisplayName).ToList();

    /// <summary>
    /// Collapses redundant SMBIOS whitespace (e.g. "HP  OMEN Gaming Laptop 17-db0xxx" -> "HP OMEN Gaming Laptop 17-db0xxx").
    /// </summary>
    public static string NormalizeDisplayModel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return MultiSpaceRegex.Replace(raw.Trim(), " ");
    }

    /// <summary>
    /// Sanitizes raw SMBIOS model strings for OEM search queries: collapses double spaces and removes
    /// trailing wildcard masks such as "17-db0xxx" -> "17-db0" so vendor search endpoints don't return zero hits or 404.
    /// </summary>
    public static string SanitizeModelForSearch(string? raw)
    {
        string normalized = NormalizeDisplayModel(raw);
        if (string.IsNullOrWhiteSpace(normalized)) return string.Empty;
        string cleaned = TrailingWildcardMaskRegex.Replace(normalized, string.Empty);
        return MultiSpaceRegex.Replace(cleaned, " ").Trim(' ', '-', '_');
    }

    /// <summary>
    /// Extracts the clean HP Product Number from SMBIOS SystemSKUNumber (e.g. "A44QSEA#AB8" -> "A44QSEA").
    /// </summary>
    public static string ExtractHpProductNumber(string? rawSku)
    {
        if (string.IsNullOrWhiteSpace(rawSku)) return string.Empty;
        string trimmed = MultiSpaceRegex.Replace(rawSku.Trim(), string.Empty);
        int hashIdx = trimmed.IndexOf('#');
        if (hashIdx > 0) trimmed = trimmed[..hashIdx];
        return trimmed.Trim();
    }

    public static string ResolveHpLocaleSegment(string? languageCode = null)
    {
        string lang = !string.IsNullOrWhiteSpace(languageCode)
            ? languageCode
            : CultureInfo.CurrentUICulture.Name;
        return lang.StartsWith("tr", StringComparison.OrdinalIgnoreCase) ? "tr-tr" : "us-en";
    }

    public IOemProvider? ResolveProvider(string manufacturer, string baseBoardManufacturer, string model)
    {
        return _providers.FirstOrDefault(p => p.Matches(manufacturer, baseBoardManufacturer, model));
    }

    public async Task<OemVendorResult> QueryDetectedSystemAsync(SystemHardwareInfo sysInfo, CancellationToken ct = default)
    {
        var provider = ResolveProvider(sysInfo.SystemManufacturer, sysInfo.BaseBoardManufacturer, sysInfo.SystemModel);
        var gpuLinks = BuildGpuChipsetLinks(sysInfo);

        if (provider == null)
        {
            string mfg = NormalizeDisplayModel(!string.IsNullOrWhiteSpace(sysInfo.BaseBoardManufacturer)
                ? sysInfo.BaseBoardManufacturer
                : sysInfo.SystemManufacturer);
            string model = NormalizeDisplayModel(!string.IsNullOrWhiteSpace(sysInfo.SystemModel)
                ? sysInfo.SystemModel
                : sysInfo.BaseBoardProduct);
            string searchModel = SanitizeModelForSearch(model);

            return new OemVendorResult
            {
                VendorName = string.IsNullOrWhiteSpace(mfg) ? "Bilinmeyen Üretici" : mfg,
                DetectedModel = model,
                SystemBoardId = sysInfo.BaseBoardProduct,
                SystemSku = sysInfo.SystemSku,
                CleanProductNumber = ExtractHpProductNumber(sysInfo.SystemSku),
                CurrentBiosVersion = sysInfo.BiosVersion,
                CurrentBiosDate = sysInfo.BiosReleaseDate,
                SupportPortalUrl = $"https://www.google.com/search?q={Uri.EscapeDataString($"{mfg} {searchModel} drivers bios")}",
                IsLiveApiResult = false,
                StatusMessage = "Özel OEM API eklentisi eşleşmedi; genel üretici araması sağlandı.",
                GpuChipsetLinks = gpuLinks
            };
        }

        var result = await provider.QueryAsync(sysInfo, null, _http, ct).ConfigureAwait(false);
        return result with { GpuChipsetLinks = gpuLinks };
    }

    public async Task<OemVendorResult> QueryCustomModelAsync(
        string vendorName,
        string modelName,
        SystemHardwareInfo? sysInfo = null,
        CancellationToken ct = default)
    {
        string cleanModel = NormalizeDisplayModel(modelName);
        var fakeInfo = sysInfo ?? new SystemHardwareInfo
        {
            SystemManufacturer = vendorName,
            BaseBoardManufacturer = vendorName,
            SystemModel = cleanModel,
            BaseBoardProduct = cleanModel
        };

        var provider = _providers.FirstOrDefault(p =>
            p.DisplayName.Equals(vendorName, StringComparison.OrdinalIgnoreCase) ||
            p.VendorKey.Equals(vendorName, StringComparison.OrdinalIgnoreCase) ||
            p.Matches(vendorName, vendorName, cleanModel));

        if (provider == null)
        {
            string searchModel = SanitizeModelForSearch(cleanModel);
            return new OemVendorResult
            {
                VendorName = vendorName,
                DetectedModel = cleanModel,
                SupportPortalUrl = $"https://www.google.com/search?q={Uri.EscapeDataString($"{vendorName} {searchModel} drivers")}",
                StatusMessage = $"'{vendorName}' için kayıtlı OEM sağlayıcı bulunamadı.",
                GpuChipsetLinks = sysInfo != null ? BuildGpuChipsetLinks(sysInfo) : Array.Empty<GpuChipsetPortalLink>()
            };
        }

        var res = await provider.QueryAsync(fakeInfo, cleanModel, _http, ct).ConfigureAwait(false);
        return res with
        {
            GpuChipsetLinks = sysInfo != null ? BuildGpuChipsetLinks(sysInfo) : Array.Empty<GpuChipsetPortalLink>()
        };
    }

    public static IReadOnlyList<GpuChipsetPortalLink> BuildGpuChipsetLinks(SystemHardwareInfo sysInfo)
    {
        var links = new List<GpuChipsetPortalLink>();
        var addedVendors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var gpu in sysInfo.Gpus)
        {
            if (gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && addedVendors.Add("NVIDIA"))
            {
                links.Add(new GpuChipsetPortalLink
                {
                    Vendor = "NVIDIA",
                    HardwareName = gpu,
                    PortalTitle = "NVIDIA GeForce Resmi Sürücü İndirme",
                    Url = "https://www.nvidia.com/en-us/drivers/"
                });
            }
            else if ((gpu.Contains("AMD", StringComparison.OrdinalIgnoreCase) || gpu.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) &&
                     addedVendors.Add("AMD_GPU"))
            {
                links.Add(new GpuChipsetPortalLink
                {
                    Vendor = "AMD",
                    HardwareName = gpu,
                    PortalTitle = "AMD Adrenalin GPU & Yonga Seti Sürücüleri",
                    Url = "https://www.amd.com/en/support/download/drivers.html"
                });
            }
            else if (gpu.Contains("Intel", StringComparison.OrdinalIgnoreCase) && addedVendors.Add("Intel_GPU"))
            {
                links.Add(new GpuChipsetPortalLink
                {
                    Vendor = "Intel",
                    HardwareName = gpu,
                    PortalTitle = "Intel Arc / Iris Xe Grafik Sürücüleri",
                    Url = "https://www.intel.com/content/www/us/en/download-center/home.html"
                });
            }
        }

        if (sysInfo.CpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase) && addedVendors.Add("AMD_CHIPSET"))
        {
            links.Add(new GpuChipsetPortalLink
            {
                Vendor = "AMD Chipset",
                HardwareName = sysInfo.CpuName,
                PortalTitle = "AMD Ryzen Chipset Resmi Sürücü Portalı",
                Url = "https://www.amd.com/en/support/download/drivers.html"
            });
        }
        else if (sysInfo.CpuVendor.Equals("Intel", StringComparison.OrdinalIgnoreCase) && addedVendors.Add("INTEL_CHIPSET"))
        {
            links.Add(new GpuChipsetPortalLink
            {
                Vendor = "Intel Chipset",
                HardwareName = sysInfo.CpuName,
                PortalTitle = "Intel Driver & Support Assistant / Yonga Seti",
                Url = "https://www.intel.com/content/www/us/en/support/detect.html"
            });
        }

        return links;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) SentinelDriver/1.0");
        return client;
    }
}

public sealed class AsusOemProvider : IOemProvider
{
    public string VendorKey => "ASUS";
    public string DisplayName => "ASUS";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "ASUS", "ASUSTeK") ||
        ContainsAny(baseBoardManufacturer, "ASUS", "ASUSTeK") ||
        ContainsAny(model, "ROG ", "TUF ", "PRIME ", "PROART", "ZENBOOK", "VIVOBOOK");

    public async Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride
            : (!string.IsNullOrWhiteSpace(sysInfo.BaseBoardProduct) ? sysInfo.BaseBoardProduct : sysInfo.SystemModel));
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);

        // Verified HTTP 200 official ASUS Download Center (never 404s on arbitrary SMBIOS strings)
        const string downloadCenterUrl = "https://www.asus.com/support/download-center/";
        string modelSupportUrl = string.IsNullOrWhiteSpace(searchModel)
            ? downloadCenterUrl
            : $"https://www.asus.com/supportonly/{Uri.EscapeDataString(searchModel)}/helpdesk_download/";
        string biosUrl = string.IsNullOrWhiteSpace(searchModel)
            ? downloadCenterUrl
            : $"https://www.asus.com/supportonly/{Uri.EscapeDataString(searchModel)}/helpdesk_bios/";

        var drivers = new List<OemDriverEntry>();
        bool liveOk = false;
        string statusMsg = $"ASUS resmi indirme merkezi hazır ({displayModel}).";

        try
        {
            string apiUrl = $"https://www.asus.com/support/api/product.asmx/GetPDDrivers?website=global&model={Uri.EscapeDataString(searchModel)}&osid=52&cpu=";
            using var resp = await http.GetAsync(apiUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("Result", out var resEl) &&
                    resEl.TryGetProperty("Obj", out var objArr) && objArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var group in objArr.EnumerateArray())
                    {
                        string category = group.TryGetProperty("Name", out var cn) ? cn.GetString() ?? "Genel" : "Genel";
                        if (!group.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var file in files.EnumerateArray().Take(3))
                        {
                            string title = file.TryGetProperty("Title", out var t) ? t.GetString() ?? "" : "";
                            string ver = file.TryGetProperty("Version", out var v) ? v.GetString() ?? "" : "";
                            string date = file.TryGetProperty("ReleaseDate", out var d) ? d.GetString() ?? "" : "";
                            string size = file.TryGetProperty("FileSize", out var s) ? s.GetString() ?? "" : "";
                            string dlUrl = "";
                            if (file.TryGetProperty("DownloadUrl", out var dlObj) && dlObj.TryGetProperty("Global", out var g))
                                dlUrl = g.GetString() ?? "";

                            drivers.Add(new OemDriverEntry
                            {
                                Category = category,
                                Title = title,
                                Version = ver,
                                ReleaseDate = date,
                                FileSize = size,
                                DownloadUrl = string.IsNullOrWhiteSpace(dlUrl) ? downloadCenterUrl : dlUrl,
                                IsBios = category.Contains("BIOS", StringComparison.OrdinalIgnoreCase)
                            });
                        }
                    }

                    if (drivers.Count > 0)
                    {
                        liveOk = true;
                        statusMsg = $"ASUS Support API üzerinden {drivers.Count} resmi sürücü kaydı alındı ({displayModel}).";
                    }
                }
            }
        }
        catch (Exception ex)
        {
            statusMsg = $"ASUS API yanıt vermedi ({ex.Message}); resmi indirme merkezi hazır.";
        }

        if (drivers.Count == 0)
        {
            drivers.Add(new OemDriverEntry
            {
                Category = "ASUS İndirme Merkezi",
                Title = $"{displayModel} — ASUS Resmi Sürücü & BIOS Merkezi",
                Version = sysInfo.BiosVersion,
                ReleaseDate = sysInfo.BiosReleaseDate,
                DownloadUrl = downloadCenterUrl,
                IsBios = true,
                Notes = "Model adını kopyalayıp ASUS Download Center arama kutusuna yapıştırarak tüm Windows 11 sürücü ve BIOS paketlerine ulaşabilirsiniz."
            });
            drivers.Add(new OemDriverEntry
            {
                Category = "Model Sayfası",
                Title = $"{displayModel} — ASUS Doğrudan Model Desteği",
                DownloadUrl = modelSupportUrl,
                Notes = "Chipset, LAN, Audio, Wi-Fi ve Bluetooth paketleri."
            });
        }

        return new OemVendorResult
        {
            VendorName = "ASUS",
            DetectedModel = displayModel,
            SystemBoardId = sysInfo.BaseBoardProduct,
            SystemSku = sysInfo.SystemSku,
            CleanProductNumber = searchModel,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = liveOk ? modelSupportUrl : downloadCenterUrl,
            BiosPortalUrl = liveOk ? biosUrl : downloadCenterUrl,
            IsLiveApiResult = liveOk,
            StatusMessage = statusMsg,
            Drivers = drivers
        };
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

public sealed class MsiOemProvider : IOemProvider
{
    public string VendorKey => "MSI";
    public string DisplayName => "MSI";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "Micro-Star", "MSI") ||
        ContainsAny(baseBoardManufacturer, "Micro-Star", "MSI");

    public async Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride
            : (!string.IsNullOrWhiteSpace(sysInfo.BaseBoardProduct) ? sysInfo.BaseBoardProduct : sysInfo.SystemModel));
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);
        string slug = Regex.Replace(searchModel, @"[^A-Za-z0-9]+", "-").Trim('-');

        // Use official MSI Support Download Center as guaranteed non-404 landing page (works for both Motherboards and Laptops)
        const string portalUrl = "https://www.msi.com/support/download";
        string searchUrl = string.IsNullOrWhiteSpace(searchModel)
            ? portalUrl
            : $"https://www.msi.com/search/{Uri.EscapeDataString(searchModel)}";

        var drivers = new List<OemDriverEntry>();
        bool liveOk = false;
        string statusMsg = $"MSI resmi indirme merkezi hazır ({displayModel}).";

        try
        {
            if (!string.IsNullOrWhiteSpace(slug))
            {
                string apiUrl = $"https://www.msi.com/api/v1/product/support/panel?product={Uri.EscapeDataString(slug)}&type=download";
                using var resp = await http.GetAsync(apiUrl, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("result", out var resultEl) &&
                        resultEl.TryGetProperty("downloads", out var dlEl))
                    {
                        foreach (var prop in dlEl.EnumerateObject())
                        {
                            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                            foreach (var item in prop.Value.EnumerateArray().Take(3))
                            {
                                drivers.Add(new OemDriverEntry
                                {
                                    Category = prop.Name,
                                    Title = item.TryGetProperty("download_title", out var t) ? t.GetString() ?? prop.Name : prop.Name,
                                    Version = item.TryGetProperty("download_version", out var v) ? v.GetString() ?? "" : "",
                                    ReleaseDate = item.TryGetProperty("download_release", out var d) ? d.GetString() ?? "" : "",
                                    FileSize = item.TryGetProperty("download_size", out var s) ? s.GetString() ?? "" : "",
                                    DownloadUrl = item.TryGetProperty("download_url", out var u) ? u.GetString() ?? portalUrl : portalUrl,
                                    IsBios = prop.Name.Contains("BIOS", StringComparison.OrdinalIgnoreCase)
                                });
                            }
                        }

                        if (drivers.Count > 0)
                        {
                            liveOk = true;
                            statusMsg = $"MSI Support Panel API üzerinden {drivers.Count} kayıt alındı ({displayModel}).";
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            statusMsg = $"MSI API yanıt vermedi ({ex.Message}); resmi destek bağlantısı hazır.";
        }

        if (drivers.Count == 0)
        {
            drivers.Add(new OemDriverEntry
            {
                Category = "BIOS & Sürücüler",
                Title = $"{displayModel} — MSI Resmi İndirme Merkezi",
                Version = sysInfo.BiosVersion,
                ReleaseDate = sysInfo.BiosReleaseDate,
                DownloadUrl = portalUrl,
                IsBios = true,
                Notes = "Model kodunu kopyalayıp MSI Destek sayfasında aratarak Windows 11 BIOS ve sürücülerini indirebilirsiniz."
            });
            drivers.Add(new OemDriverEntry
            {
                Category = "Model Arama",
                Title = $"{displayModel} — MSI Site İçi Model Araması",
                DownloadUrl = searchUrl
            });
        }

        return new OemVendorResult
        {
            VendorName = "MSI",
            DetectedModel = displayModel,
            SystemBoardId = sysInfo.BaseBoardProduct,
            SystemSku = sysInfo.SystemSku,
            CleanProductNumber = searchModel,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = portalUrl,
            BiosPortalUrl = searchUrl,
            IsLiveApiResult = liveOk,
            StatusMessage = statusMsg,
            Drivers = drivers
        };
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

public sealed class HpOemProvider : IOemProvider
{
    public string VendorKey => "HP";
    public string DisplayName => "HP / OMEN";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "HP", "Hewlett-Packard") ||
        ContainsAny(baseBoardManufacturer, "HP", "Hewlett-Packard") ||
        ContainsAny(model, "OMEN", "Victus", "Pavilion", "EliteBook", "ProBook", "Envy", "Spectre");

    public Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride
            : (!string.IsNullOrWhiteSpace(sysInfo.SystemModel) ? sysInfo.SystemModel : sysInfo.BaseBoardProduct));
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);
        string boardId = sysInfo.BaseBoardProduct?.Trim() ?? string.Empty;
        string rawSku = sysInfo.SystemSku?.Trim() ?? string.Empty;
        string cleanProductNo = OemVendorService.ExtractHpProductNumber(rawSku);
        string hpLookupToken = !string.IsNullOrWhiteSpace(cleanProductNo) ? cleanProductNo : searchModel;

        // Verified live HTTP 200 official HP Software & Driver Downloads landing page (never /drivers/laptops?q= or /drivers/results which hang/404!)
        string locale = OemVendorService.ResolveHpLocaleSegment();
        string portalUrl = $"https://support.hp.com/{locale}/drivers";
        string searchUrl = string.IsNullOrWhiteSpace(hpLookupToken)
            ? portalUrl
            : $"https://support.hp.com/{locale}/search?q={Uri.EscapeDataString(hpLookupToken)}";
        string biosSearchUrl = string.IsNullOrWhiteSpace(hpLookupToken)
            ? portalUrl
            : $"https://support.hp.com/{locale}/search?q={Uri.EscapeDataString($"{hpLookupToken} BIOS")}";

        string skuNote = !string.IsNullOrWhiteSpace(cleanProductNo)
            ? $"HP Ürün Kodu (SKU): {cleanProductNo} ({rawSku}) · Kopyalayıp HP sürücü portalındaki ürün arama kutusuna yapıştırabilir veya 'HP ürününüzü algılasın' seçeneğini kullanabilirsiniz."
            : $"Model: {searchModel} · HP sürücü portalında model adınızı aratarak Windows 11 sürücü ve BIOS paketlerine ulaşabilirsiniz.";

        string biosNote = !string.IsNullOrWhiteSpace(sysInfo.BiosVersion)
            ? $"Yüklü BIOS: {sysInfo.BiosVersion} ({sysInfo.BiosReleaseDate}) · Board ID: {(string.IsNullOrWhiteSpace(boardId) ? "-" : boardId)}"
            : "BIOS bilgisi SMBIOS üzerinden okunuyor.";

        var drivers = new List<OemDriverEntry>
        {
            new()
            {
                Category = "HP Drivers & Software",
                Title = $"{displayModel} — Resmi HP Yazılım ve Sürücü İndirme Portalı",
                DownloadUrl = portalUrl,
                Notes = skuNote
            },
            new()
            {
                Category = "BIOS & Firmware",
                Title = $"{displayModel} ({hpLookupToken}) — HP Resmi BIOS / SoftPaq Araması",
                Version = sysInfo.BiosVersion,
                ReleaseDate = sysInfo.BiosReleaseDate,
                DownloadUrl = biosSearchUrl,
                IsBios = true,
                Notes = biosNote
            },
            new()
            {
                Category = "HP Ürün Araması",
                Title = $"HP Destek Portalında '{hpLookupToken}' Ara",
                DownloadUrl = searchUrl,
                Notes = "Audio (Realtek/Poly), Touchpad, OMEN Gaming Hub, Chipset ve WLAN SoftPaq belgeleri."
            }
        };

        string statusSku = !string.IsNullOrWhiteSpace(cleanProductNo) ? $", SKU: {cleanProductNo}" : "";
        return Task.FromResult(new OemVendorResult
        {
            VendorName = "HP",
            DetectedModel = displayModel,
            SystemBoardId = boardId,
            SystemSku = rawSku,
            CleanProductNumber = hpLookupToken,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = portalUrl,
            BiosPortalUrl = searchUrl,
            IsLiveApiResult = false,
            StatusMessage = $"HP sistem algılandı: {displayModel} (Board ID: {boardId}{statusSku}, BIOS: {sysInfo.BiosVersion}).",
            Drivers = drivers
        });
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

public sealed class LenovoOemProvider : IOemProvider
{
    public string VendorKey => "LENOVO";
    public string DisplayName => "Lenovo";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "Lenovo") || ContainsAny(baseBoardManufacturer, "Lenovo") ||
        ContainsAny(model, "ThinkPad", "Legion", "IdeaPad", "Yoga", "LOQ");

    public Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride) ? modelOverride : sysInfo.SystemModel);
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);
        const string portalUrl = "https://pcsupport.lenovo.com/";
        string searchUrl = string.IsNullOrWhiteSpace(searchModel)
            ? portalUrl
            : $"https://pcsupport.lenovo.com/us/en/search?query={Uri.EscapeDataString(searchModel)}";

        var drivers = new List<OemDriverEntry>
        {
            new()
            {
                Category = "Sürücüler & BIOS",
                Title = $"{displayModel} — Lenovo PCSupport Resmi Portalı",
                Version = sysInfo.BiosVersion,
                ReleaseDate = sysInfo.BiosReleaseDate,
                DownloadUrl = portalUrl,
                IsBios = true,
                Notes = "Otomatik ürün algılama veya model kodunu yapıştırarak tüm Windows 11 BIOS ve sürücü paketlerine erişin."
            },
            new()
            {
                Category = "Model Araması",
                Title = $"{displayModel} — Lenovo Destek Araması",
                DownloadUrl = searchUrl
            }
        };

        return Task.FromResult(new OemVendorResult
        {
            VendorName = "Lenovo",
            DetectedModel = displayModel,
            SystemBoardId = sysInfo.BaseBoardProduct,
            SystemSku = sysInfo.SystemSku,
            CleanProductNumber = searchModel,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = portalUrl,
            BiosPortalUrl = searchUrl,
            IsLiveApiResult = false,
            StatusMessage = $"Lenovo PCSupport portal bağlantısı hazır ({displayModel}).",
            Drivers = drivers
        });
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

public sealed class GigabyteOemProvider : IOemProvider
{
    public string VendorKey => "GIGABYTE";
    public string DisplayName => "Gigabyte / AORUS";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "Gigabyte", "AORUS") || ContainsAny(baseBoardManufacturer, "Gigabyte", "AORUS");

    public Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride) ? modelOverride : sysInfo.BaseBoardProduct);
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);
        const string portalUrl = "https://www.gigabyte.com/Support/Consumer/Download";
        string searchUrl = string.IsNullOrWhiteSpace(searchModel)
            ? portalUrl
            : $"https://www.gigabyte.com/Search?kw={Uri.EscapeDataString(searchModel)}";

        return Task.FromResult(new OemVendorResult
        {
            VendorName = "Gigabyte",
            DetectedModel = displayModel,
            SystemBoardId = sysInfo.BaseBoardProduct,
            SystemSku = sysInfo.SystemSku,
            CleanProductNumber = searchModel,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = portalUrl,
            BiosPortalUrl = searchUrl,
            StatusMessage = $"Gigabyte / AORUS destek bağlantısı hazır ({displayModel}).",
            Drivers = new[]
            {
                new OemDriverEntry { Category = "BIOS & Sürücüler", Title = $"{displayModel} — Gigabyte İndirme Merkezi", Version = sysInfo.BiosVersion, DownloadUrl = portalUrl, IsBios = true },
                new OemDriverEntry { Category = "Model Araması", Title = $"{displayModel} — Gigabyte Site Araması", DownloadUrl = searchUrl }
            }
        });
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

public sealed class AsrockOemProvider : IOemProvider
{
    public string VendorKey => "ASROCK";
    public string DisplayName => "ASRock";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "ASRock") || ContainsAny(baseBoardManufacturer, "ASRock");

    public Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride) ? modelOverride : sysInfo.BaseBoardProduct);
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);
        const string supportRoot = "https://www.asrock.com/support/index.asp";
        string modelUrl = string.IsNullOrWhiteSpace(searchModel)
            ? supportRoot
            : $"https://www.asrock.com/support/index.asp?Model={Uri.EscapeDataString(searchModel)}";

        return Task.FromResult(new OemVendorResult
        {
            VendorName = "ASRock",
            DetectedModel = displayModel,
            SystemBoardId = sysInfo.BaseBoardProduct,
            SystemSku = sysInfo.SystemSku,
            CleanProductNumber = searchModel,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = modelUrl,
            BiosPortalUrl = supportRoot,
            StatusMessage = $"ASRock destek bağlantısı hazır ({displayModel}).",
            Drivers = new[]
            {
                new OemDriverEntry { Category = "BIOS & Sürücüler", Title = $"{displayModel} — ASRock Resmi İndirme Sayfası", Version = sysInfo.BiosVersion, DownloadUrl = modelUrl, IsBios = true }
            }
        });
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

public sealed class DellOemProvider : IOemProvider
{
    public string VendorKey => "DELL";
    public string DisplayName => "Dell / Alienware";

    public bool Matches(string manufacturer, string baseBoardManufacturer, string model) =>
        ContainsAny(manufacturer, "Dell", "Alienware") || ContainsAny(baseBoardManufacturer, "Dell", "Alienware");

    public Task<OemVendorResult> QueryAsync(SystemHardwareInfo sysInfo, string? modelOverride, HttpClient http, CancellationToken ct)
    {
        string displayModel = OemVendorService.NormalizeDisplayModel(!string.IsNullOrWhiteSpace(modelOverride) ? modelOverride : sysInfo.SystemModel);
        string searchModel = OemVendorService.SanitizeModelForSearch(displayModel);
        const string portalUrl = "https://www.dell.com/support/home/en-us?app=drivers";
        const string supportHome = "https://www.dell.com/support/home/en-us";

        return Task.FromResult(new OemVendorResult
        {
            VendorName = "Dell",
            DetectedModel = displayModel,
            SystemBoardId = sysInfo.BaseBoardProduct,
            SystemSku = sysInfo.SystemSku,
            CleanProductNumber = searchModel,
            CurrentBiosVersion = sysInfo.BiosVersion,
            CurrentBiosDate = sysInfo.BiosReleaseDate,
            SupportPortalUrl = portalUrl,
            BiosPortalUrl = supportHome,
            StatusMessage = $"Dell Support portal bağlantısı hazır ({displayModel}).",
            Drivers = new[]
            {
                new OemDriverEntry
                {
                    Category = "BIOS & Sürücüler",
                    Title = $"{displayModel} — Dell Resmi Sürücüler ve İndirmeler",
                    Version = sysInfo.BiosVersion,
                    DownloadUrl = portalUrl,
                    IsBios = true,
                    Notes = "Service Tag veya model adını kopyalayıp Dell Support arama kutusuna yapıştırabilirsiniz."
                }
            }
        });
    }

    private static bool ContainsAny(string src, params string[] terms) =>
        !string.IsNullOrWhiteSpace(src) && terms.Any(t => src.Contains(t, StringComparison.OrdinalIgnoreCase));
}

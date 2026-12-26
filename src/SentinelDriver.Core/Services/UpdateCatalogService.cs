using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class UpdateCatalogService : IDisposable
{
    private const string CatalogBaseUrl = "https://www.catalog.update.microsoft.com";
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private SemaphoreSlim _concurrency;
    private int _scanNodeCount;
    private readonly ConcurrentDictionary<string, IReadOnlyList<CatalogCandidate>> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CatalogDetailMetadata> _detailCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex RowRegex = new(
        @"<tr[^>]*id=""(?<uid>[0-9a-fA-F\-]{36})_R\d+""[^>]*>(?<row>.*?)</tr>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CellRegex = new(
        @"<td[^>]*>(?<cell>.*?)</td>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TagStripRegex = new(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HiddenSpanRegex = new(@"<span\b[^>]*style\s*=\s*[""'][^""']*display\s*:\s*none[^""']*[""'][^>]*>.*?</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CleanSizeTokenRegex = new(@"\b\d+(?:[\.,]\d+)?\s*(?:B|KB|MB|GB)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex VenDevRegex = new(@"(PCI\\VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}|USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}|HDAUDIO\\FUNC_[0-9A-F]{2}&VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SubsysRegex = new(@"SUBSYS_([0-9A-F]{8})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SubsysVendorRegex = new(@"SUBSYS_[0-9A-F]{4}([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HdaudioSubsysVendorRegex = new(@"SUBSYS_([0-9A-F]{4})([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DownloadUrlRegex = new(@"downloadInformation\[\d+\]\.files\[\d+\]\.url\s*=\s*'([^']+\.cab)'", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Sha1InUrlRegex = new(@"_([0-9a-fA-F]{40})\.cab", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> OemVendorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["103C"] = "HP OEM",
        ["17AA"] = "Lenovo OEM",
        ["1028"] = "Dell OEM",
        ["1043"] = "ASUS OEM",
        ["1462"] = "MSI OEM",
        ["1458"] = "Gigabyte OEM",
        ["1849"] = "ASRock OEM",
        ["1025"] = "Acer OEM",
        ["1558"] = "Clevo OEM"
    };

    public sealed record CatalogDetailMetadata(
        string Architecture,
        string DriverClass,
        string DriverManufacturer,
        string DriverModel,
        string Version,
        IReadOnlyList<string> HardwareIds);

    public UpdateCatalogService(HttpClient? httpClient = null, int scanNodeCount = 10)
    {
        _ownsHttpClient = httpClient == null;
        _scanNodeCount = Math.Clamp(scanNodeCount, 2, 32);
        _concurrency = new SemaphoreSlim(_scanNodeCount, _scanNodeCount);
        _http = httpClient ?? CreateDefaultHttpClient();
    }

    public int ScanNodeCount => _scanNodeCount;

    public void ConfigureScanNodes(int nodeCount)
    {
        int clamped = Math.Clamp(nodeCount, 2, 32);
        if (clamped == _scanNodeCount) return;
        _scanNodeCount = clamped;
        var old = Interlocked.Exchange(ref _concurrency, new SemaphoreSlim(clamped, clamped));
        try { old.Dispose(); } catch { }
    }

    public static HttpClient CreateSharedPooledHttpClient(int timeoutSeconds = 15)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxConnectionsPerServer = 24,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return client;
    }

    /// <summary>
    /// Releases transient query/detail caches after a scan completes so memory stays minimal at idle.
    /// </summary>
    public void ClearTransientCache()
    {
        _searchCache.Clear();
        _detailCache.Clear();
    }

    public void Dispose()
    {
        ClearTransientCache();
        _concurrency.Dispose();
        if (_ownsHttpClient)
            _http.Dispose();
    }

    private static HttpClient CreateDefaultHttpClient() => CreateSharedPooledHttpClient(timeoutSeconds: 15);

    public async Task<IReadOnlyList<DriverUpdateResult>> CheckDevicesAsync(
        IEnumerable<InstalledDriver> devices,
        string systemArch = "AMD64",
        string? localOemSubsysVendor = null,
        IProgress<(int Completed, int Total, string CurrentDevice)>? progress = null,
        CancellationToken ct = default,
        int? maxParallelNodes = null,
        Action<DriverUpdateResult, int, int>? onResultReady = null)
    {
        var list = devices.ToList();
        var results = new DriverUpdateResult[list.Count];
        int completed = 0;
        int nodes = Math.Clamp(maxParallelNodes ?? _scanNodeCount, 2, 32);
        if (nodes != _scanNodeCount) ConfigureScanNodes(nodes);

        var indexed = list.Select((d, i) => (Device: d, Index: i));
        await Parallel.ForEachAsync(
            indexed,
            new ParallelOptions { MaxDegreeOfParallelism = nodes, CancellationToken = ct },
            async (entry, token) =>
            {
                var res = await CheckSingleDeviceAsync(entry.Device, systemArch, localOemSubsysVendor, token).ConfigureAwait(false);
                results[entry.Index] = res;
                int done = Interlocked.Increment(ref completed);
                progress?.Report((done, list.Count, entry.Device.DeviceName));
                onResultReady?.Invoke(res, done, list.Count);
            }).ConfigureAwait(false);

        return results;
    }

    public async Task<DriverUpdateResult> CheckSingleDeviceAsync(
        InstalledDriver device,
        string systemArch = "AMD64",
        string? localOemSubsysVendor = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(device.CpuVendorMismatchWarning))
        {
            return new DriverUpdateResult
            {
                Device = device,
                Status = DriverComparisonStatus.Incompatible,
                Notes = device.CpuVendorMismatchWarning
            };
        }

        var queries = BuildMultiTierQueries(device);
        if (queries.Count == 0)
        {
            return new DriverUpdateResult
            {
                Device = device,
                Status = DriverComparisonStatus.NoMatch,
                Notes = "Sorgulanabilir Hardware ID bulunamadı."
            };
        }

        var rawCandidatesById = new Dictionary<string, CatalogCandidate>(StringComparer.OrdinalIgnoreCase);
        var executedQueries = new List<string>();

        foreach (var query in queries)
        {
            ct.ThrowIfCancellationRequested();
            executedQueries.Add(query);

            var searchHits = await SearchCatalogRawAsync(query, ct).ConfigureAwait(false);
            foreach (var hit in searchHits.Take(12))
            {
                rawCandidatesById.TryAdd(hit.UpdateId, hit);
            }

            // If Tier 1 exact SUBSYS yielded good driver results, still check Tier 2 if fewer than 3 hits
            if (rawCandidatesById.Count >= 6)
                break;
        }

        if (rawCandidatesById.Count == 0)
        {
            return new DriverUpdateResult
            {
                Device = device,
                Status = DriverComparisonStatus.NoMatch,
                QueriesExecuted = executedQueries,
                Notes = "Microsoft Update Catalog üzerinde aday paket bulunamadı."
            };
        }

        // Skip obvious Extension packages BEFORE fetching ScopedViewInline.aspx to slash HTTP traffic,
        // and enrich only the top 6 most recent non-extension candidates concurrently!
        var topRaw = rawCandidatesById.Values
            .Where(c => !c.IsExtensionPackage)
            .OrderByDescending(c => c.LastUpdated ?? DateTime.MinValue)
            .ThenByDescending(c => c.WindowsVersionScore)
            .Take(6)
            .ToList();

        if (topRaw.Count == 0)
            topRaw = rawCandidatesById.Values.OrderByDescending(c => c.LastUpdated ?? DateTime.MinValue).Take(4).ToList();

        var enriched = new List<CatalogCandidate>();
        var enrichTasks = topRaw.Select(async raw =>
        {
            var meta = await FetchUpdateDetailsAsync(raw.UpdateId, ct).ConfigureAwait(false);
            return EvaluateCandidate(device, raw, meta, systemArch, localOemSubsysVendor);
        });

        enriched.AddRange(await Task.WhenAll(enrichTasks).ConfigureAwait(false));

        return SelectBestCandidates(device, enriched, executedQueries);
    }

    public static IReadOnlyList<string> BuildMultiTierQueries(InstalledDriver device)
    {
        var queries = new List<string>();
        void AddUnique(string? q)
        {
            if (string.IsNullOrWhiteSpace(q)) return;
            var cleaned = q.Trim();
            if (!queries.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                queries.Add(cleaned);
        }

        // Tier 1: Exact OEM SUBSYS HWID (without &REV_ if a SUBSYS without REV exists, or with SUBSYS)
        var subsysNoRev = device.HardwareIds.FirstOrDefault(h =>
            h.Contains("SUBSYS_", StringComparison.OrdinalIgnoreCase) &&
            !h.Contains("&REV_", StringComparison.OrdinalIgnoreCase));
        var subsysAny = device.HardwareIds.FirstOrDefault(h =>
            h.Contains("SUBSYS_", StringComparison.OrdinalIgnoreCase));
        AddUnique(subsysNoRev ?? subsysAny);

        // Tier 2: MatchingDeviceId
        if (!string.IsNullOrWhiteSpace(device.MatchingDeviceId))
            AddUnique(device.MatchingDeviceId);

        // Tier 3: Generic VEN&DEV / VID&PID or shortest non-CC hardware id
        foreach (var hw in device.HardwareIds)
        {
            var m = VenDevRegex.Match(hw);
            if (m.Success)
            {
                AddUnique(m.Groups[1].Value);
                break;
            }
        }

        if (queries.Count == 0 && device.HardwareIds.Count > 0)
            AddUnique(device.HardwareIds[0]);

        return queries;
    }

    public async Task<IReadOnlyList<CatalogCandidate>> SearchCatalogRawAsync(string query, CancellationToken ct = default)
    {
        if (_searchCache.TryGetValue(query, out var cached))
            return cached;

        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_searchCache.TryGetValue(query, out cached))
                return cached;

            string url = $"{CatalogBaseUrl}/Search.aspx?q={Uri.EscapeDataString(query)}";
            string html = await GetStringWithBackoffAsync(url, ct).ConfigureAwait(false);
            var parsed = string.IsNullOrWhiteSpace(html) ? Array.Empty<CatalogCandidate>() : ParseSearchResultsHtml(html);
            _searchCache[query] = parsed;
            return parsed;
        }
        catch
        {
            return Array.Empty<CatalogCandidate>();
        }
        finally
        {
            _concurrency.Release();
        }
    }

    public async Task<CatalogDetailMetadata> FetchUpdateDetailsAsync(string updateId, CancellationToken ct = default)
    {
        if (_detailCache.TryGetValue(updateId, out var cached))
            return cached;

        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_detailCache.TryGetValue(updateId, out cached))
                return cached;

            string url = $"{CatalogBaseUrl}/ScopedViewInline.aspx?updateid={Uri.EscapeDataString(updateId)}";
            string html = await GetStringWithBackoffAsync(url, ct).ConfigureAwait(false);
            var meta = string.IsNullOrWhiteSpace(html)
                ? new CatalogDetailMetadata("", "", "", "", "", Array.Empty<string>())
                : ParseScopedViewHtml(html);
            _detailCache[updateId] = meta;
            return meta;
        }
        catch
        {
            return new CatalogDetailMetadata("", "", "", "", "", Array.Empty<string>());
        }
        finally
        {
            _concurrency.Release();
        }
    }

    public async Task<(IReadOnlyList<string> Urls, string PrimarySha1)> FetchDownloadUrlsAsync(
        string updateId,
        CancellationToken ct = default)
    {
        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string payload = "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]";
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("updateIDs", payload)
            });

            using var resp = await _http.PostAsync($"{CatalogBaseUrl}/DownloadDialog.aspx", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (Array.Empty<string>(), string.Empty);

            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseDownloadDialogHtml(html);
        }
        catch
        {
            return (Array.Empty<string>(), string.Empty);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    public static IReadOnlyList<CatalogCandidate> ParseSearchResultsHtml(string html)
    {
        var list = new List<CatalogCandidate>();
        if (string.IsNullOrWhiteSpace(html)) return list;

        foreach (Match rowMatch in RowRegex.Matches(html))
        {
            string uid = rowMatch.Groups["uid"].Value;
            string rowHtml = rowMatch.Groups["row"].Value;
            var cells = CellRegex.Matches(rowHtml).Select(m => CleanHtmlText(m.Groups["cell"].Value)).ToList();

            // Catalog table columns: [0]=empty/icon, [1]=Title, [2]=Products, [3]=Classification, [4]=LastUpdated, [5]=Version, [6]=Size
            if (cells.Count < 7) continue;

            string title = cells[1];
            string products = cells[2];
            string classification = cells[3];
            DateTime? lastUpdated = ParseCatalogDate(cells[4]);
            string version = cells[5];
            string sizeText = CleanSizeText(cells[6]);
            long sizeBytes = ParseSizeToBytes(sizeText);

            var (winVer, winScore) = ScoreWindowsTarget(products, title);

            list.Add(new CatalogCandidate
            {
                UpdateId = uid,
                Title = title,
                Products = products,
                Classification = classification,
                LastUpdated = lastUpdated,
                Version = version,
                SizeText = sizeText,
                SizeBytes = sizeBytes,
                IsExtensionPackage = IsExtension(title, classification, ""),
                TargetWindowsVersion = winVer,
                WindowsVersionScore = winScore
            });
        }

        return list;
    }

    /// <summary>
    /// Parses ScopedViewInline.aspx HTML using a balanced &lt;div&gt; depth parser for id="driverhwIDs"
    /// so ALL hardware IDs nested in inner &lt;div&gt; tags are extracted without truncating at the first &lt;/div&gt;.
    /// </summary>
    public static CatalogDetailMetadata ParseScopedViewHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new CatalogDetailMetadata("", "", "", "", "", Array.Empty<string>());

        // Microsoft Catalog renders architecture as text node inside <div id="archDiv"> after the separator span!
        string arch = ExtractArchFromScopedView(html);

        string driverClass = ExtractByIdText(html, "ScopedViewHandler_driverClass");
        string driverMfg = ExtractByIdText(html, "ScopedViewHandler_driverManufacturer");
        string driverModel = ExtractByIdText(html, "ScopedViewHandler_driverModel");
        string version = ExtractByIdText(html, "ScopedViewHandler_version");

        var hwIds = ExtractBalancedDivHardwareIds(html, "driverhwIDs");
        return new CatalogDetailMetadata(arch, driverClass, driverMfg, driverModel, version, hwIds);
    }

    public static IReadOnlyList<string> ExtractBalancedDivHardwareIds(string html, string elementId = "driverhwIDs")
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(html)) return result;

        // Locate the opening <div ... id="driverhwIDs" ...>
        var startRegex = new Regex($@"<div\b[^>]*\bid\s*=\s*[""']{Regex.Escape(elementId)}[""'][^>]*>", RegexOptions.IgnoreCase);
        var startMatch = startRegex.Match(html);
        if (!startMatch.Success)
            return result;

        int contentStart = startMatch.Index + startMatch.Length;
        int depth = 1;
        int pos = contentStart;
        var divTokenRegex = new Regex(@"</?div\b[^>]*>", RegexOptions.IgnoreCase);

        int contentEnd = html.Length;
        foreach (Match token in divTokenRegex.Matches(html, contentStart))
        {
            bool isClosing = token.Value.StartsWith("</", StringComparison.OrdinalIgnoreCase);
            bool isSelfClosing = token.Value.EndsWith("/>", StringComparison.Ordinal);

            if (isClosing)
                depth--;
            else if (!isSelfClosing)
                depth++;

            if (depth == 0)
            {
                contentEnd = token.Index;
                break;
            }
            pos = token.Index + token.Length;
        }

        string innerHtml = html[contentStart..contentEnd];

        // Replace block boundaries (<div...>, </div>, <br>, <li>, <p>) with newlines before stripping tags
        string separated = Regex.Replace(innerHtml, @"</?(div|br|p|li|tr|td)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        string stripped = WebUtility.HtmlDecode(TagStripRegex.Replace(separated, ""));

        foreach (var rawLine in stripped.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            // Filter out label headers like "Hardware IDs:"
            if (line.Equals("Hardware IDs", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("Hardware IDs:", StringComparison.OrdinalIgnoreCase))
                continue;

            // Typical HWIDs contain '\' (PCI\..., USB\..., HID\..., ACPI\..., SWC\..., HDAUDIO\..., etc.)
            if (line.Contains('\\') || line.StartsWith("ACPI", StringComparison.OrdinalIgnoreCase))
            {
                if (!result.Contains(line, StringComparer.OrdinalIgnoreCase))
                    result.Add(line);
            }
        }

        return result;
    }

    public static (IReadOnlyList<string> Urls, string PrimarySha1) ParseDownloadDialogHtml(string html)
    {
        var urls = new List<string>();
        foreach (Match m in DownloadUrlRegex.Matches(html))
        {
            string url = m.Groups[1].Value.Replace("\\/", "/");
            if (!urls.Contains(url, StringComparer.OrdinalIgnoreCase))
                urls.Add(url);
        }

        string sha1 = string.Empty;
        if (urls.Count > 0)
        {
            var shaMatch = Sha1InUrlRegex.Match(urls[0]);
            if (shaMatch.Success)
                sha1 = shaMatch.Groups[1].Value.ToLowerInvariant();
        }

        return (urls, sha1);
    }

    private async Task<string> GetStringWithBackoffAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                int code = (int)resp.StatusCode;
                if ((code == 429 || code >= 500) && attempt == 0)
                {
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }
                return string.Empty;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (attempt == 0)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    continue;
                }
                return string.Empty;
            }
        }
        return string.Empty;
    }

    public static CatalogCandidate EvaluateCandidate(
        InstalledDriver device,
        CatalogCandidate raw,
        CatalogDetailMetadata meta,
        string systemArch = "AMD64",
        string? localOemSubsysVendor = null)
    {
        string effectiveVersion = !string.IsNullOrWhiteSpace(raw.Version) && raw.Version != "n/a"
            ? raw.Version
            : meta.Version;
        string effectiveArch = meta.Architecture;
        string effectiveClass = meta.DriverClass;
        bool isExt = raw.IsExtensionPackage || IsExtension(raw.Title, raw.Classification, effectiveClass);

        var candidate = raw with
        {
            Version = effectiveVersion,
            Architecture = effectiveArch,
            DriverClass = effectiveClass,
            DriverManufacturer = meta.DriverManufacturer,
            DriverModel = meta.DriverModel,
            HardwareIds = meta.HardwareIds,
            IsExtensionPackage = isExt
        };

        // 1. Exclude Extension packages from base driver comparison
        if (isExt)
        {
            return candidate with
            {
                ComparisonStatus = DriverComparisonStatus.Incompatible,
                RejectionReason = "Extension paketi — temel sürücü karşılaştırması dışında bırakıldı."
            };
        }

        // 2. Architecture filter (AMD64 / neutral only; reject ARM64 / x86-only)
        if (!IsArchitectureCompatible(effectiveArch, raw.Title, raw.Products, systemArch))
        {
            return candidate with
            {
                ComparisonStatus = DriverComparisonStatus.Incompatible,
                RejectionReason = $"Mimari uyumsuz ({effectiveArch} != {systemArch})."
            };
        }

        // 2b. OS / Product target compatibility (reject Windows Server-only, legacy Win7/8/Vista/XP-only, Mobile/HoloLens-only)
        if (!IsProductOsCompatible(raw.Products, raw.Title))
        {
            return candidate with
            {
                ComparisonStatus = DriverComparisonStatus.Incompatible,
                RejectionReason = $"Hedef işletim sistemi uyumsuz ({raw.Products})."
            };
        }

        // 3. Class compatibility check
        if (!IsDriverClassCompatible(device.DeviceClass, effectiveClass, raw.Title))
        {
            return candidate with
            {
                ComparisonStatus = DriverComparisonStatus.Incompatible,
                RejectionReason = $"Sürücü sınıfı uyumsuz (Yerel: {device.DeviceClass}, Katalog: {effectiveClass})."
            };
        }

        // 4. Exact HWID & OEM SUBSYS membership check
        var (tier, matchedId, isOemSubsys, oemBadge, hwidRejection) = EvaluateHwidMembership(
            device, meta.HardwareIds, localOemSubsysVendor ?? device.OemSubsysVendorCode);

        if (tier == HwidMatchTier.None)
        {
            return candidate with
            {
                ComparisonStatus = DriverComparisonStatus.Incompatible,
                RejectionReason = hwidRejection
            };
        }

        // 5. Branch-aware version comparison
        var compStatus = CompareDriverVersions(device.DriverVersion, effectiveVersion, device.DriverDate, raw.LastUpdated);

        return candidate with
        {
            MatchTier = tier,
            MatchedHardwareId = matchedId,
            IsOemSubsysMatch = isOemSubsys,
            OemBadge = oemBadge,
            ComparisonStatus = compStatus
        };
    }

    public static bool IsArchitectureCompatible(string catalogArch, string title, string products, string systemArch = "AMD64")
    {
        string combined = $"{catalogArch} {title} {products}";
        if (systemArch.Equals("AMD64", StringComparison.OrdinalIgnoreCase))
        {
            bool hasAmd64 = catalogArch.Contains("AMD64", StringComparison.OrdinalIgnoreCase) ||
                            catalogArch.Contains("x64", StringComparison.OrdinalIgnoreCase);
            bool hasArm64 = catalogArch.Contains("ARM64", StringComparison.OrdinalIgnoreCase) ||
                            Regex.IsMatch(title, @"\bARM64\b", RegexOptions.IgnoreCase) ||
                            Regex.IsMatch(products, @"\bARM64\b", RegexOptions.IgnoreCase);
            bool hasX86Only = (catalogArch.Equals("X86", StringComparison.OrdinalIgnoreCase) ||
                               catalogArch.Equals("i386", StringComparison.OrdinalIgnoreCase) ||
                               (catalogArch.Contains("X86", StringComparison.OrdinalIgnoreCase) && !hasAmd64));

            if (hasAmd64) return true;
            if (hasArm64 || hasX86Only) return false;
            if (catalogArch.Contains("IA64", StringComparison.OrdinalIgnoreCase)) return false;

            // Neutral/empty arch allowed when not explicitly ARM64/x86-only
            return true;
        }

        return string.IsNullOrWhiteSpace(catalogArch) ||
               catalogArch.Contains(systemArch, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rejects packages targeting only incompatible OS families (Windows Server-only, legacy Win7/8/8.1/Vista/XP-only,
    /// Windows Mobile/Phone/HoloLens/Xbox-only) when running on desktop Windows 10/11 Client.
    /// </summary>
    public static bool IsProductOsCompatible(string products, string title)
    {
        string text = $"{products} {title}".Trim();
        if (string.IsNullOrWhiteSpace(text))
            return true;

        bool hasModernClient =
            text.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Windows 10", StringComparison.OrdinalIgnoreCase);

        if (hasModernClient)
        {
            // Reject Windows 10 Mobile / HoloLens / Team-only when no regular Windows 10/11 desktop product is present
            bool isMobileOnly =
                (text.Contains("Windows 10 Mobile", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("HoloLens", StringComparison.OrdinalIgnoreCase)) &&
                !text.Contains("Client", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("Servicing", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("Vibranium", StringComparison.OrdinalIgnoreCase) &&
                !text.Contains("Windows 11", StringComparison.OrdinalIgnoreCase);
            return !isMobileOnly;
        }

        bool isServerOnly = text.Contains("Windows Server", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("Azure Stack", StringComparison.OrdinalIgnoreCase);
        bool isLegacyOnly = Regex.IsMatch(text, @"\bWindows\s+(7|8(\.1)?|Vista|XP|2000)\b", RegexOptions.IgnoreCase);
        bool isEmbeddedOnly = text.Contains("Windows Phone", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("Windows Embedded", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("HoloLens", StringComparison.OrdinalIgnoreCase);

        if (isServerOnly || isLegacyOnly || isEmbeddedOnly)
            return false;

        return true;
    }

    public static bool IsExtension(string title, string classification, string driverClass)
    {
        return classification.Contains("Extension", StringComparison.OrdinalIgnoreCase) ||
               driverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase) ||
               Regex.IsMatch(title, @"\bExtension\b", RegexOptions.IgnoreCase) ||
               title.Contains("- Extension -", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDriverClassCompatible(string localClass, string catalogClass, string title)
    {
        if (string.IsNullOrWhiteSpace(localClass) || string.IsNullOrWhiteSpace(catalogClass))
            return true;

        string l = NormalizeClass(localClass);
        string c = NormalizeClass(catalogClass);

        if (l.Equals(c, StringComparison.OrdinalIgnoreCase))
            return true;

        // Microsoft Update Catalog maps many chipset/HID/sensor/audio/system devices to "OtherHardware"
        if (c.Equals("OtherHardware", StringComparison.OrdinalIgnoreCase))
            return !l.Equals("Display", StringComparison.OrdinalIgnoreCase);

        // Catalog uses "Video" for Display adapters
        if (l.Equals("Display", StringComparison.OrdinalIgnoreCase) && c.Equals("Video", StringComparison.OrdinalIgnoreCase))
            return true;

        // Audio endpoints / MEDIA / SoftwareComponent nuances
        if (l.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) &&
            (c.Equals("Audio", StringComparison.OrdinalIgnoreCase) || c.Equals("Media", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (l.Equals("Net", StringComparison.OrdinalIgnoreCase) && c.Equals("Network", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static string NormalizeClass(string cls)
    {
        return cls.Trim() switch
        {
            var s when s.Equals("Video", StringComparison.OrdinalIgnoreCase) => "Display",
            var s when s.Equals("Display", StringComparison.OrdinalIgnoreCase) => "Display",
            var s when s.Equals("Network", StringComparison.OrdinalIgnoreCase) => "Net",
            var s when s.Equals("Networking", StringComparison.OrdinalIgnoreCase) => "Net",
            var s when s.Equals("Net", StringComparison.OrdinalIgnoreCase) => "Net",
            var s when s.Equals("Audio", StringComparison.OrdinalIgnoreCase) => "Media",
            var s when s.Equals("Sound", StringComparison.OrdinalIgnoreCase) => "Media",
            var s when s.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) => "Media",
            var s when s.Equals("Other hardware", StringComparison.OrdinalIgnoreCase) => "OtherHardware",
            var s when s.Equals("OtherHardware", StringComparison.OrdinalIgnoreCase) => "OtherHardware",
            var s => s
        };
    }

    public static (HwidMatchTier Tier, string MatchedId, bool IsOemSubsys, string OemBadge, string RejectionReason)
        EvaluateHwidMembership(
            InstalledDriver device,
            IReadOnlyList<string> packageHardwareIds,
            string? localOemSubsysVendor)
    {
        if (packageHardwareIds.Count == 0)
            return (HwidMatchTier.None, "", false, "Universal", "Katalog paketinde Hardware ID listesi bulunamadı.");

        var localHwSet = new HashSet<string>(device.HardwareIds, StringComparer.OrdinalIgnoreCase);
        var localCompatSet = new HashSet<string>(device.CompatibleIds, StringComparer.OrdinalIgnoreCase);

        // Check foreign OEM SUBSYS trap:
        // If package lists SUBSYS-specific IDs ONLY and NONE of them match the local device's exact SUBSYS/HardwareIds,
        // reject it (e.g. Lenovo 17AA package on an HP 103C machine!).
        var localSubsysCodes = device.HardwareIds
            .Select(h => SubsysRegex.Match(h))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value.ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pkgSubsysIds = packageHardwareIds.Where(h => SubsysRegex.IsMatch(h)).ToList();
        var pkgGenericIds = packageHardwareIds.Where(h => !SubsysRegex.IsMatch(h)).ToList();

        // 1. Exact SUBSYS match in local HardwareIds
        foreach (var pkgId in pkgSubsysIds)
        {
            if (localHwSet.Contains(pkgId))
            {
                string badge = ResolveOemBadge(pkgId, localOemSubsysVendor);
                return (HwidMatchTier.ExactSubsys, pkgId, true, badge, "");
            }
        }

        // Also match SUBSYS ignoring &REV_ suffix if exact VEN+DEV+SUBSYS matches
        foreach (var pkgId in pkgSubsysIds)
        {
            string pkgNoRev = StripRev(pkgId);
            var matchedLocal = device.HardwareIds.FirstOrDefault(l => StripRev(l).Equals(pkgNoRev, StringComparison.OrdinalIgnoreCase));
            if (matchedLocal != null)
            {
                string badge = ResolveOemBadge(pkgId, localOemSubsysVendor);
                return (HwidMatchTier.ExactSubsys, pkgId, true, badge, "");
            }
        }

        // If package is strictly SUBSYS-scoped (no generic VEN&DEV IDs) and didn't match our SUBSYS, it's a foreign OEM package!
        if (pkgSubsysIds.Count > 0 && pkgGenericIds.Count == 0)
        {
            var foreignVendor = pkgSubsysIds
                .Select(id => SubsysVendorRegex.Match(id))
                .FirstOrDefault(m => m.Success)?.Groups[1].Value.ToUpperInvariant() ?? "Bilinmeyen";
            string foreignLabel = OemVendorNames.TryGetValue(foreignVendor, out var name) ? name : $"SUBSYS {foreignVendor}";
            return (HwidMatchTier.None, "", false, "Universal",
                $"Farklı OEM SUBSYS reddedildi (Paket: {foreignLabel}, Yerel: {localOemSubsysVendor ?? "Genel"}).");
        }

        // 2. Exact MatchingDeviceId match
        if (!string.IsNullOrWhiteSpace(device.MatchingDeviceId))
        {
            var match = packageHardwareIds.FirstOrDefault(p =>
                p.Equals(device.MatchingDeviceId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                bool isSubsys = SubsysRegex.IsMatch(match);
                return (HwidMatchTier.MatchingId, match, isSubsys, isSubsys ? ResolveOemBadge(match, localOemSubsysVendor) : "Universal", "");
            }
        }

        // 3. Exact generic HardwareId match (e.g., PCI\VEN_xxxx&DEV_xxxx)
        foreach (var pkgId in pkgGenericIds)
        {
            if (localHwSet.Contains(pkgId))
                return (HwidMatchTier.GenericVenDev, pkgId, false, "Universal", "");

            string pkgNoRev = StripRev(pkgId);
            if (device.HardwareIds.Any(l => StripRev(l).Equals(pkgNoRev, StringComparison.OrdinalIgnoreCase)))
                return (HwidMatchTier.GenericVenDev, pkgId, false, "Universal", "");
        }

        // 4. CompatibleId match (only for non-trivial compatible IDs, never broad PCI\CC_ alone unless device has no VEN/DEV)
        foreach (var pkgId in pkgGenericIds)
        {
            if (localCompatSet.Contains(pkgId) && !pkgId.StartsWith("PCI\\CC_", StringComparison.OrdinalIgnoreCase))
                return (HwidMatchTier.CompatibleId, pkgId, false, "Universal", "");
        }

        return (HwidMatchTier.None, "", false, "Universal", "Paket HWID listesi yerel aygıt HWID/CompatibleID kümesiyle eşleşmedi.");
    }

    public static DriverComparisonStatus CompareDriverVersions(
        string? installedVersionStr,
        string? candidateVersionStr,
        DateTime? installedDate,
        DateTime? candidateDate)
    {
        bool hasInst = TryParseDriverVersion(installedVersionStr, out var instVer);
        bool hasCand = TryParseDriverVersion(candidateVersionStr, out var candVer);

        if (!hasInst)
            return hasCand ? DriverComparisonStatus.UpdateAvailable : DriverComparisonStatus.NoMatch;
        if (!hasCand)
            return DriverComparisonStatus.NoMatch;

        // Branch-aware comparison:
        // E.g. Realtek NetAdapterCx 1168.x vs NDIS 10.x — major version diverges drastically
        if (IsDifferentDriverBranch(instVer, candVer))
        {
            // Surface as AltBranch if candidate is newer-dated (or comparable date), otherwise InstalledNewer
            if (candidateDate.HasValue && installedDate.HasValue && candidateDate.Value.Date > installedDate.Value.Date)
                return DriverComparisonStatus.AltBranch;
            if (!installedDate.HasValue && candidateDate.HasValue)
                return DriverComparisonStatus.AltBranch;
            return DriverComparisonStatus.AltBranch;
        }

        int cmp = candVer.CompareTo(instVer);
        if (cmp > 0) return DriverComparisonStatus.UpdateAvailable;
        if (cmp == 0) return DriverComparisonStatus.UpToDate;
        return DriverComparisonStatus.InstalledNewer;
    }

    public static bool IsDifferentDriverBranch(Version installed, Version candidate)
    {
        if (installed.Major == candidate.Major)
            return false;

        // Realtek NetAdapterCx (1168.x, 1125.x, 1126.x) vs NDIS (10.x)
        if ((installed.Major >= 1000 && candidate.Major < 100) ||
            (candidate.Major >= 1000 && installed.Major < 100))
            return true;

        // Large major jump like 10.x vs 6001.x or 32.x vs 10.x where major is a different driver architecture
        if (Math.Abs(installed.Major - candidate.Major) >= 50)
            return true;

        return false;
    }

    public static DriverUpdateResult SelectBestCandidates(
        InstalledDriver device,
        IReadOnlyList<CatalogCandidate> evaluated,
        IReadOnlyList<string> executedQueries)
    {
        var compatible = evaluated
            .Where(c => c.ComparisonStatus != DriverComparisonStatus.Incompatible && c.ComparisonStatus != DriverComparisonStatus.NoMatch)
            .ToList();

        if (compatible.Count == 0)
        {
            var reason = evaluated.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.RejectionReason))?.RejectionReason
                         ?? "Uyumlu sürücü paketi bulunamadı.";
            return new DriverUpdateResult
            {
                Device = device,
                Candidates = evaluated,
                Status = DriverComparisonStatus.NoMatch,
                QueriesExecuted = executedQueries,
                Notes = reason
            };
        }

        // Same-branch candidates prioritized over AltBranch
        var sameBranch = compatible
            .Where(c => c.ComparisonStatus != DriverComparisonStatus.AltBranch)
            .OrderByDescending(c => c.ComparisonStatus == DriverComparisonStatus.UpdateAvailable ? 1 : 0)
            .ThenByDescending(c => c.IsOemSubsysMatch ? 1 : 0)
            .ThenByDescending(c => TryParseDriverVersion(c.Version, out var v) ? v : new Version(0, 0, 0, 0))
            .ThenByDescending(c => c.WindowsVersionScore)
            .ThenByDescending(c => c.LastUpdated ?? DateTime.MinValue)
            .ToList();

        var altBranch = compatible
            .Where(c => c.ComparisonStatus == DriverComparisonStatus.AltBranch)
            .OrderByDescending(c => c.LastUpdated ?? DateTime.MinValue)
            .ThenByDescending(c => c.IsOemSubsysMatch ? 1 : 0)
            .ThenByDescending(c => c.WindowsVersionScore)
            .FirstOrDefault();

        var best = sameBranch.FirstOrDefault() ?? altBranch;
        var finalStatus = best?.ComparisonStatus ?? DriverComparisonStatus.NoMatch;

        // If same-branch is UpToDate/InstalledNewer, keep altBranch visible if newer-dated
        if (altBranch != null && best != null && best.ComparisonStatus != DriverComparisonStatus.UpdateAvailable)
        {
            if (altBranch.LastUpdated.HasValue && device.DriverDate.HasValue &&
                altBranch.LastUpdated.Value.Date <= device.DriverDate.Value.Date)
            {
                altBranch = null;
            }
        }

        string note = finalStatus switch
        {
            DriverComparisonStatus.UpdateAvailable => $"Güncelleme mevcut: {best!.Version} ({best.OemBadge}, {best.MatchTier})",
            DriverComparisonStatus.UpToDate => $"Sürücü güncel ({device.DriverVersion}).",
            DriverComparisonStatus.InstalledNewer => $"Yüklü sürücü ({device.DriverVersion}) katalogdan ({best!.Version}) daha yeni.",
            DriverComparisonStatus.AltBranch => $"Alternatif dal mevcut: {best!.Version} (Mevcut: {device.DriverVersion}).",
            _ => "Uyumlu güncelleme bulunamadı."
        };

        return new DriverUpdateResult
        {
            Device = device,
            Candidates = evaluated,
            BestCandidate = best,
            AlternateBranchCandidate = best == altBranch ? null : altBranch,
            Status = finalStatus,
            QueriesExecuted = executedQueries,
            Notes = note
        };
    }

    public static bool TryParseDriverVersion(string? versionText, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(versionText)) return false;

        var parts = versionText.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4) return false;

        var nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < 0)
                return false;
            nums[i] = n;
        }
        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    private static (string Label, int Score) ScoreWindowsTarget(string products, string title)
    {
        string text = $"{products} {title}";
        if (text.Contains("26H2", StringComparison.OrdinalIgnoreCase)) return ("Windows 11 26H2", 100);
        if (text.Contains("25H2", StringComparison.OrdinalIgnoreCase)) return ("Windows 11 25H2", 95);
        if (text.Contains("24H2", StringComparison.OrdinalIgnoreCase)) return ("Windows 11 24H2", 90);
        if (text.Contains("23H2", StringComparison.OrdinalIgnoreCase)) return ("Windows 11 23H2", 85);
        if (text.Contains("22H2", StringComparison.OrdinalIgnoreCase) && text.Contains("Windows 11", StringComparison.OrdinalIgnoreCase)) return ("Windows 11 22H2", 80);
        if (text.Contains("Windows 11", StringComparison.OrdinalIgnoreCase)) return ("Windows 11", 75);
        if (text.Contains("Windows 10", StringComparison.OrdinalIgnoreCase)) return ("Windows 10", 50);
        return ("Genel Windows", 30);
    }

    public static string ResolveOemBadge(string hwid, string? localOemVendor)
    {
        if (string.IsNullOrWhiteSpace(hwid))
            return "Universal";

        // HDAUDIO SUBSYS layout is VVVVDDDD (upper 16 bits = codec/board vendor; e.g. 00AA0100 = AMD standard HDMI codec,
        // 104D7900 = Sony OEM). Never misread the low 16 bits ("0100") as a PCI OEM vendor ID!
        if (hwid.StartsWith("HDAUDIO\\", StringComparison.OrdinalIgnoreCase))
        {
            var hm = HdaudioSubsysVendorRegex.Match(hwid);
            if (!hm.Success) return "Universal";

            string fullSubsys = (hm.Groups[1].Value + hm.Groups[2].Value).ToUpperInvariant();
            string upperVendor = hm.Groups[1].Value.ToUpperInvariant();

            // Known reference HDMI/DisplayPort audio codec SUBSYS IDs (AMD 00AA0100, NVIDIA 00000000, Intel 80860101)
            if (fullSubsys == "00AA0100" || upperVendor is "00AA" or "0000" or "8086" or "1002" or "10DE")
                return "Universal";

            if (OemVendorNames.TryGetValue(upperVendor, out var hdOem))
                return hdOem;

            return $"OEM ({upperVendor})";
        }

        // Standard PCI SUBSYS layout: SUBSYS_DDDDVVVV (low 16 bits = PCI Subsystem Vendor ID)
        var m = SubsysVendorRegex.Match(hwid);
        string code = m.Success ? m.Groups[1].Value.ToUpperInvariant() : (localOemVendor ?? "");
        if (!string.IsNullOrWhiteSpace(code) && OemVendorNames.TryGetValue(code, out var name))
            return name;
        if (code is "1002" or "10DE" or "8086" or "10EC" or "0000")
            return "Universal";
        return string.IsNullOrWhiteSpace(code) ? "OEM" : $"OEM ({code})";
    }

    public static string CleanSizeText(string rawSizeCell)
    {
        if (string.IsNullOrWhiteSpace(rawSizeCell)) return string.Empty;
        var m = CleanSizeTokenRegex.Match(rawSizeCell);
        return m.Success ? MultiSpaceRegex.Replace(m.Value, " ").Trim() : rawSizeCell.Trim();
    }

    private static string ExtractArchFromScopedView(string html)
    {
        // Primary: <div id="archDiv"><span id="ScopedViewHandler_labelArchitecture_Separator">Architecture:</span> AMD64</div>
        var divMatch = Regex.Match(html, @"<div\b[^>]*id\s*=\s*[""']archDiv[""'][^>]*>(?<val>.*?)</div>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (divMatch.Success)
        {
            string cleaned = CleanHtmlText(divMatch.Groups["val"].Value);
            cleaned = Regex.Replace(cleaned, @"^Architecture\s*:?\s*", "", RegexOptions.IgnoreCase).Trim();
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned;
        }

        string direct = ExtractByIdText(html, "ScopedViewHandler_arch");
        return Regex.Replace(direct, @"^Architecture\s*:?\s*", "", RegexOptions.IgnoreCase).Trim();
    }

    private static string StripRev(string hwid) =>
        Regex.Replace(hwid, @"&REV_[0-9A-F]{2}", "", RegexOptions.IgnoreCase).Trim();

    private static string ExtractByIdText(string html, string id)
    {
        var m = Regex.Match(html, $@"id\s*=\s*[""']{Regex.Escape(id)}[""'][^>]*>(?<val>.*?)</(span|div)>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return m.Success ? CleanHtmlText(m.Groups["val"].Value) : string.Empty;
    }

    private static string ExtractSpanOrDivById(string html, params string[] ids)
    {
        foreach (var id in ids)
        {
            var val = ExtractByIdText(html, id);
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return string.Empty;
    }

    private static string CleanHtmlText(string raw)
    {
        string noHidden = HiddenSpanRegex.Replace(raw, " ");
        string decoded = WebUtility.HtmlDecode(TagStripRegex.Replace(noHidden, " "));
        return MultiSpaceRegex.Replace(decoded, " ").Trim();
    }

    private static DateTime? ParseCatalogDate(string text)
    {
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt;
        if (DateTime.TryParseExact(text, new[] { "M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            return dt;
        return null;
    }

    private static long ParseSizeToBytes(string sizeText)
    {
        var m = Regex.Match(sizeText, @"([\d\.,]+)\s*(KB|MB|GB|B)", RegexOptions.IgnoreCase);
        if (!m.Success) return 0;
        if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            return 0;

        return m.Groups[2].Value.ToUpperInvariant() switch
        {
            "GB" => (long)(val * 1024 * 1024 * 1024),
            "MB" => (long)(val * 1024 * 1024),
            "KB" => (long)(val * 1024),
            _ => (long)val
        };
    }
}

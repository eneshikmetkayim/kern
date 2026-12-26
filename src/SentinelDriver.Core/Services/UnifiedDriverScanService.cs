using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed record UnifiedScanProgress(
    int Completed,
    int Total,
    int ActiveNodes,
    double ElapsedSeconds,
    string CurrentDevice,
    DriverUpdateResult? LatestResult = null);

public sealed record UnifiedScanReport(
    IReadOnlyList<DriverUpdateResult> Results,
    long RemoteScanElapsedMs,
    int ScanNodesUsed);

public sealed class UnifiedDriverScanService : IDisposable
{
    private readonly UpdateCatalogService _catalog;
    private readonly NvidiaDriverProvider _nvidia = new();
    private readonly AmdDriverProvider _amd = new();
    private readonly IntelDriverProvider _intel = new();
    private readonly HttpClient _sharedHttp;

    public UnifiedDriverScanService(UpdateCatalogService catalog, HttpClient? sharedHttp = null)
    {
        _catalog = catalog;
        _sharedHttp = sharedHttp ?? UpdateCatalogService.CreateSharedPooledHttpClient(timeoutSeconds: 15);
    }

    public void Dispose()
    {
        _sharedHttp.Dispose();
    }

    /// <summary>
    /// Selects broadened hardware scope (GPUs, Chipset, Network/BT, Audio/APO, Storage/NVMe, USB, HID/Touchpad, Camera/Biometrics, Firmware)
    /// deduplicated by primary HWID so remote nodes never duplicate work.
    /// </summary>
    public static IReadOnlyList<InstalledDriver> SelectExpandedTargets(
        IReadOnlyList<InstalledDriver> allDrivers,
        int maxCount = 35)
    {
        var priorityClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Display"] = 1,
            ["Net"] = 2,
            ["Bluetooth"] = 3,
            ["MEDIA"] = 4,
            ["AudioProcessingObject"] = 5,
            ["Biometric"] = 6,
            ["Camera"] = 7,
            ["HIDClass"] = 8,
            ["Mouse"] = 9,
            ["SCSIAdapter"] = 10,
            ["USB"] = 11,
            ["Firmware"] = 12,
            ["System"] = 13
        };

        return allDrivers
            .Where(d => d.HardwareIds.Count > 0 &&
                        string.IsNullOrWhiteSpace(d.CpuVendorMismatchWarning) &&
                        (d.InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("HDAUDIO\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("ACPI\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("UEFI\\", StringComparison.OrdinalIgnoreCase)) &&
                        (!d.DriverProviderName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                         d.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
                         d.DeviceClass.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
                         d.DeviceClass.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => priorityClasses.TryGetValue(d.DeviceClass, out int rank) ? rank : 50)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .GroupBy(d => d.HardwareIds[0], StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(maxCount)
            .ToList();
    }

    public async Task<UnifiedScanReport> ScanAllAsync(
        IReadOnlyList<InstalledDriver> allDrivers,
        SystemHardwareInfo sysInfo,
        AppSettings settings,
        string? localOemSubsysVendor = null,
        int maxCatalogTargets = 25,
        IProgress<UnifiedScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        int nodes = settings.ResolveEffectiveScanNodes();
        _catalog.ConfigureScanNodes(nodes);

        var targets = SelectExpandedTargets(allDrivers, maxCatalogTargets);

        // Identify special vendor targets so they run through their direct official provider instead of duplicate generic calls
        var resultsBag = new ConcurrentBag<DriverUpdateResult>();
        var handledInstances = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        var workItems = new List<(string Label, Func<CancellationToken, Task<DriverUpdateResult?>> Work)>();

        // 1. Direct NVIDIA Official GPUs
        if (settings.EnableNvidiaSource)
        {
            foreach (var gpu in allDrivers.Where(d =>
                d.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) &&
                d.InstanceId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)))
            {
                if (handledInstances.TryAdd(gpu.InstanceId, 1))
                {
                    var captured = gpu;
                    workItems.Add((captured.DeviceName, token => _nvidia.CheckGpuAsync(captured, sysInfo, settings.NvidiaBranch, _sharedHttp, token)));
                }
            }
        }

        // 2. Direct AMD Official GPUs & AMD Chipset Platform
        if (settings.EnableAmdSource)
        {
            foreach (var gpu in allDrivers.Where(d =>
                d.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) &&
                d.InstanceId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase)))
            {
                if (handledInstances.TryAdd(gpu.InstanceId, 1))
                {
                    var captured = gpu;
                    workItems.Add((captured.DeviceName, async token =>
                        await _amd.CheckAmdGpuAsync(captured, _catalog, sysInfo.Architecture, localOemSubsysVendor, token).ConfigureAwait(false)));
                }
            }

            bool hasAmdPlatform = sysInfo.CpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase) ||
                                  allDrivers.Any(d => d.InstanceId.Contains("VEN_1022", StringComparison.OrdinalIgnoreCase));
            if (hasAmdPlatform)
            {
                workItems.Add(("AMD Ryzen Chipset", _ => Task.FromResult<DriverUpdateResult?>(_amd.BuildAmdChipsetSummary(allDrivers, sysInfo))));
            }
        }

        // 3. Intel Expanded Platform (Graphics, Wi-Fi, BT, Chipset, Ethernet, ME, RST, Serial IO, SST)
        if (settings.EnableIntelSource)
        {
            foreach (var intelDev in targets.Where(IntelDriverProvider.IsIntelHardware))
            {
                if (handledInstances.TryAdd(intelDev.InstanceId, 1))
                {
                    var captured = intelDev;
                    workItems.Add((captured.DeviceName, token => _intel.CheckIntelDeviceAsync(captured, sysInfo, _catalog, localOemSubsysVendor, token)));
                }
            }
        }

        // 4. Microsoft Update Catalog across all remaining devices
        if (settings.EnableCatalogSource)
        {
            foreach (var dev in targets)
            {
                if (handledInstances.ContainsKey(dev.InstanceId)) continue;
                var captured = dev;
                workItems.Add((captured.DeviceName, async token =>
                {
                    var res = await _catalog.CheckSingleDeviceAsync(captured, sysInfo.Architecture, localOemSubsysVendor, token).ConfigureAwait(false);
                    var cat = HardwareCategoryClassifier.Classify(captured);
                    return res with { Category = cat, SourceLabel = "Microsoft Catalog" };
                }));
            }
        }

        int total = workItems.Count;
        int completed = 0;

        await Parallel.ForEachAsync(
            workItems,
            new ParallelOptions { MaxDegreeOfParallelism = nodes, CancellationToken = ct },
            async (item, token) =>
            {
                DriverUpdateResult? res = null;
                try
                {
                    res = await item.Work(token).ConfigureAwait(false);
                    if (res != null)
                        resultsBag.Add(res);
                }
                catch { }

                int done = Interlocked.Increment(ref completed);
                progress?.Report(new UnifiedScanProgress(
                    done,
                    total,
                    nodes,
                    Math.Round(sw.Elapsed.TotalSeconds, 1),
                    item.Label,
                    res));
            }).ConfigureAwait(false);

        sw.Stop();
        _catalog.ClearTransientCache();

        var ordered = resultsBag
            .OrderBy(r => r.Status)
            .ThenBy(r => r.Category)
            .ThenBy(r => r.Device.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new UnifiedScanReport(ordered, sw.ElapsedMilliseconds, nodes);
    }
}

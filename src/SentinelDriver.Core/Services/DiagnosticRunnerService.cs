using System.Diagnostics;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class DiagnosticRunnerService
{
    private readonly HardwareInventoryService _inventory;
    private readonly UpdateCatalogService _catalog;
    private readonly OemVendorService _oem;
    private readonly MsiModeService _msi;
    private readonly InputLagTuningService _inputLag;
    private readonly SchedulerService _scheduler;
    private readonly AppSettingsService _settingsService;

    public DiagnosticRunnerService(
        HardwareInventoryService inventory,
        UpdateCatalogService catalog,
        OemVendorService oem,
        MsiModeService msi,
        InputLagTuningService inputLag,
        SchedulerService scheduler,
        AppSettingsService? settingsService = null)
    {
        _inventory = inventory;
        _catalog = catalog;
        _oem = oem;
        _msi = msi;
        _inputLag = inputLag;
        _scheduler = scheduler;
        _settingsService = settingsService ?? new AppSettingsService();
    }

    /// <summary>
    /// Selects high-value real physical devices (Display, Net, Media, Bluetooth, HID/Touchpad, Chipset)
    /// for Update Catalog checks.
    /// </summary>
    public static IReadOnlyList<InstalledDriver> SelectCatalogTargetDevices(
        IReadOnlyList<InstalledDriver> allDrivers,
        int maxCount = 40)
    {
        var priorityClasses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Display"] = 1,
            ["Net"] = 2,
            ["Bluetooth"] = 3,
            ["MEDIA"] = 4,
            ["Biometric"] = 5,
            ["Camera"] = 6,
            ["HIDClass"] = 7,
            ["USB"] = 8,
            ["System"] = 9
        };

        return allDrivers
            .Where(d => d.HardwareIds.Count > 0 &&
                        string.IsNullOrWhiteSpace(d.CpuVendorMismatchWarning) &&
                        (d.InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("HDAUDIO\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase) ||
                         d.InstanceId.StartsWith("ACPI\\", StringComparison.OrdinalIgnoreCase)) &&
                        !d.DriverProviderName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => priorityClasses.TryGetValue(d.DeviceClass, out int rank) ? rank : 50)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .GroupBy(d => d.HardwareIds[0], StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(maxCount)
            .ToList();
    }

    public async Task<SmokeTestReport> RunReadOnlySmokeTestAsync(int catalogSampleSize = 5, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var errors = new List<string>();
        var settings = _settingsService.Load();

        var swLocal = Stopwatch.StartNew();
        var sysInfo = await _inventory.GetSystemHardwareInfoAsync(ct).ConfigureAwait(false);
        var (drivers, missing) = await _inventory.ScanDevicesAsync(sysInfo, ct).ConfigureAwait(false);
        swLocal.Stop();

        string? localSubsysVendor = drivers
            .Where(d => !string.IsNullOrWhiteSpace(d.OemSubsysVendorCode))
            .GroupBy(d => d.OemSubsysVendorCode!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

        // Run parallel unified scan (NVIDIA Official + AMD GPU/Chipset + Intel + Microsoft Update Catalog)
        using var unified = new UnifiedDriverScanService(_catalog);
        UnifiedScanReport unifiedReport;
        try
        {
            unifiedReport = await unified.ScanAllAsync(drivers, sysInfo, settings, localSubsysVendor, maxCatalogTargets: catalogSampleSize, progress: null, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warnings.Add($"Birleşik tarama uyarısı: {ex.Message}");
            unifiedReport = new UnifiedScanReport(Array.Empty<DriverUpdateResult>(), 0, settings.ResolveEffectiveScanNodes());
        }

        // Run OEM, MSI, InputLag concurrently!
        var oemTask = QueryOemSafeAsync(sysInfo, warnings, ct);
        var msiTask = _msi.EnumeratePciDevicesAsync(ct);
        var inputLagTask = _inputLag.InspectAllAsync(ct);

        await Task.WhenAll(oemTask, msiTask, inputLagTask).ConfigureAwait(false);

        var oemResult = oemTask.Result;
        var msiDevices = msiTask.Result;
        var inputLag = inputLagTask.Result;
        var schedule = _scheduler.LoadConfig();

        _catalog.ClearTransientCache();

        return new SmokeTestReport
        {
            ExecutedAt = DateTimeOffset.Now,
            LocalScanElapsedMs = swLocal.ElapsedMilliseconds,
            RemoteScanElapsedMs = unifiedReport.RemoteScanElapsedMs,
            ScanNodesUsed = unifiedReport.ScanNodesUsed,
            SystemInfo = sysInfo,
            TotalInstalledDrivers = drivers.Count,
            DevicesNeedingRestart = drivers.Count(d => d.NeedsRestart),
            DevicesWithExtendedInfs = drivers.Count(d => d.ExtendedInfs.Count > 0),
            MissingDevicesCount = missing.Count,
            MissingDevices = missing.Take(25).ToList(),
            CatalogSampleResults = unifiedReport.Results,
            OemResult = oemResult,
            MsiTotalPciDevices = msiDevices.Count,
            MsiSafeCount = msiDevices.Count(d => d.RiskLevel == MsiRiskLevel.SafeRecommended),
            MsiCautionCount = msiDevices.Count(d => d.RiskLevel == MsiRiskLevel.Caution),
            MsiHighRiskLockedCount = msiDevices.Count(d => d.RiskLevel == MsiRiskLevel.HighRiskLocked),
            MsiSampleDevices = msiDevices.Take(15).ToList(),
            InputLag = inputLag,
            Schedule = schedule,
            Warnings = warnings,
            Errors = errors
        };
    }

    private async Task<OemVendorResult> QueryOemSafeAsync(SystemHardwareInfo sysInfo, List<string> warnings, CancellationToken ct)
    {
        try
        {
            return await _oem.QueryDetectedSystemAsync(sysInfo, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warnings.Add($"OEM sorgu uyarısı: {ex.Message}");
            return new OemVendorResult { VendorName = sysInfo.SystemManufacturer, DetectedModel = sysInfo.SystemModel };
        }
    }

    public async Task<LastCheckSummary> RunBackgroundCheckAsync(bool dryRun = false, CancellationToken ct = default)
    {
        var settings = _settingsService.Load();
        var sysInfo = await _inventory.GetSystemHardwareInfoAsync(ct).ConfigureAwait(false);
        var (drivers, missing) = await _inventory.ScanDevicesAsync(sysInfo, ct).ConfigureAwait(false);

        string? localSubsysVendor = drivers
            .Where(d => !string.IsNullOrWhiteSpace(d.OemSubsysVendorCode))
            .GroupBy(d => d.OemSubsysVendorCode!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

        using var unified = new UnifiedDriverScanService(_catalog);
        var report = await unified.ScanAllAsync(drivers, sysInfo, settings, localSubsysVendor, maxCatalogTargets: 25, progress: null, ct)
            .ConfigureAwait(false);

        var updates = report.Results
            .Where(r => r.Status == DriverComparisonStatus.UpdateAvailable && r.BestCandidate != null)
            .ToList();

        var summary = new LastCheckSummary
        {
            CheckedAt = DateTimeOffset.Now,
            TotalDriversScanned = drivers.Count,
            UpdatesAvailableCount = updates.Count,
            MissingDevicesCount = missing.Count,
            UpdateTitles = updates.Select(u => $"{u.Device.DeviceName} -> {u.BestCandidate!.Version} ({u.SourceLabel})").ToList(),
            MissingDeviceNames = missing.Select(m => $"{m.DeviceName} ({m.ReasonLabel})").ToList()
        };

        _catalog.ClearTransientCache();

        if (!dryRun)
            _scheduler.SaveLastCheckSummary(summary);

        return summary;
    }
}

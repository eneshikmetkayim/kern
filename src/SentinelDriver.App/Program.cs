using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SentinelDriver.App.Services;
using SentinelDriver.Core;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App;

public static class Program
{
    private const int ATTACH_PARENT_PROCESS = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    public static int Main(string[] args)
    {
        var culture = new CultureInfo("tr-TR");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        bool isSmokeTest = args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        bool isBackgroundCheck = args.Any(a => a.Equals("--background-check", StringComparison.OrdinalIgnoreCase));
        bool isArchBenchmark = args.Any(a => a.Equals("--arch-benchmark", StringComparison.OrdinalIgnoreCase));
        bool isDryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));

        // Pure headless execution: NEVER initializes WPF, DirectX, or Wpf.Ui!
        if (isSmokeTest)
            return RunSmokeTestHeadlessAsync().GetAwaiter().GetResult();

        if (isArchBenchmark)
            return RunArchBenchmarkHeadlessAsync().GetAwaiter().GetResult();

        if (isBackgroundCheck)
            return RunBackgroundCheckHeadlessAsync(isDryRun).GetAwaiter().GetResult();

        // Interactive WPF GUI launch
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static async Task<int> RunSmokeTestHeadlessAsync()
    {
        try
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch { }

        using var catalog = new UpdateCatalogService();
        using var oem = new OemVendorService();
        var inventory = new HardwareInventoryService();
        var registryBackup = new RegistryBackupService();
        var msi = new MsiModeService(registryBackup);
        var inputLag = new InputLagTuningService(registryBackup);
        var scheduler = new SchedulerService();
        var runner = new DiagnosticRunnerService(inventory, catalog, oem, msi, inputLag, scheduler);

        try
        {
            var report = await runner.RunReadOnlySmokeTestAsync(catalogSampleSize: 5).ConfigureAwait(false);
            SentinelPaths.EnsureDirectories();
            string reportPath = Path.Combine(SentinelPaths.BaseDataDir, "smoke_test_report.json");
            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, jsonOpts)).ConfigureAwait(false);

            var sb = new StringBuilder();
            sb.AppendLine($"=== {AppBrand.DisplayTitleWithVersion} Smoke Test (Read-Only Headless Diagnostic) ===");
            sb.AppendLine($"Timing: LocalScan={report.LocalScanElapsedMs}ms | RemoteScan={report.RemoteScanElapsedMs}ms | ParallelNodes={report.ScanNodesUsed}");
            sb.AppendLine($"OS: {report.SystemInfo.OsName} (Build {report.SystemInfo.OsBuild}, {report.SystemInfo.OsDisplayVersion}, {report.SystemInfo.Architecture})");
            sb.AppendLine($"System: {report.SystemInfo.SystemManufacturer} {report.SystemInfo.SystemModel}");
            sb.AppendLine($"Motherboard: {report.SystemInfo.BaseBoardManufacturer} {report.SystemInfo.BaseBoardProduct} | BIOS: {report.SystemInfo.BiosVersion} ({report.SystemInfo.BiosReleaseDate})");
            sb.AppendLine($"CPU: {report.SystemInfo.CpuName} (Vendor: {report.SystemInfo.CpuVendor}) | RAM: {report.SystemInfo.TotalRamGb} GB");
            sb.AppendLine($"GPUs: {string.Join(" | ", report.SystemInfo.Gpus)}");
            sb.AppendLine($"Admin Mode: {report.SystemInfo.IsElevated}");
            sb.AppendLine($"PnP Drivers: {report.TotalInstalledDrivers} | ExtendedInfs: {report.DevicesWithExtendedInfs} | NeedsRestart: {report.DevicesNeedingRestart}");
            sb.AppendLine($"Missing/Problem/Inbox Devices: {report.MissingDevicesCount}");
            foreach (var m in report.MissingDevices.Take(6))
                sb.AppendLine($"  - [{m.ReasonLabel}] {m.DeviceName} ({m.InfName})");
            sb.AppendLine($"Unified Driver Scan Sample ({report.CatalogSampleResults.Count} devices, {report.ScanNodesUsed} nodes):");
            foreach (var c in report.CatalogSampleResults)
            {
                string candInfo = c.BestCandidate != null
                    ? $"{c.BestCandidate.Version} [{c.SourceLabel}, {c.BestCandidate.OemBadge}]"
                    : "None";
                sb.AppendLine($"  - [{c.Category}] {c.Device.DeviceName} (Inst: {(!string.IsNullOrWhiteSpace(c.InstalledMarketingVersion) ? c.InstalledMarketingVersion : c.Device.DriverVersion)}) => {c.Status} | Best: {candInfo} | {c.Notes}");
            }
            sb.AppendLine($"OEM Hub: {report.OemResult.VendorName} | Model: {report.OemResult.DetectedModel} | BoardID: {report.OemResult.SystemBoardId} | Portal: {report.OemResult.SupportPortalUrl}");
            sb.AppendLine($"MSI Mode PCIe Devices: Total={report.MsiTotalPciDevices}, Safe={report.MsiSafeCount}, Caution={report.MsiCautionCount}, HighRiskLocked={report.MsiHighRiskLockedCount}");
            sb.AppendLine($"Timer Resolution: Min={report.InputLag.TimerResolution.MinMs}ms, Max={report.InputLag.TimerResolution.MaxMs}ms, Current={report.InputLag.TimerResolution.CurrentMs}ms");
            sb.AppendLine($"Network Adapters: {report.InputLag.NetworkAdapters.Count} | Power Plans: {report.InputLag.PowerPlans.Count} | AC USB3 LPM: {report.InputLag.ActiveUsb3LpmAc}");
            sb.AppendLine($"Warnings: {report.Warnings.Count} | Errors: {report.Errors.Count}");
            sb.AppendLine($"Report JSON: {reportPath}");

            Console.WriteLine(sb.ToString());
            MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SMOKE TEST FAILED: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunArchBenchmarkHeadlessAsync()
    {
        try
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch { }

        try
        {
            var inventory = new HardwareInventoryService();
            var sysInfo = await inventory.GetSystemHardwareInfoAsync().ConfigureAwait(false);
            var storage = new StorageHealthService();
            var disks = await storage.InspectDisksAsync().ConfigureAwait(false);
            var bcd = await new BcdAuditService().AuditCurrentAsync().ConfigureAwait(false);
            var profile = await new DynamicSystemProfiler().ProfileAsync(sysInfo, disks).ConfigureAwait(false);
            var alignment = new ArchitectureAlignmentService().EvaluateLive(profile, bcd);
            var bench = await new ArchitectureBenchmarkService().RunFiveMetricBenchmarkAsync("HP OMEN Baseline (A)").ConfigureAwait(false);

            string dpcSummary = bench.HasCounterTelemetry && bench.DpcTimePercent.HasValue && bench.InterruptTimePercent.HasValue
                ? $"Samples={bench.DpcSampleCount} | DPC Med={bench.DpcTimePercent.Value:F2}% (Max={bench.DpcTimeMaxPercent ?? bench.DpcTimePercent.Value:F2}%) | Intr Med={bench.InterruptTimePercent.Value:F2}% | Intr/sec={bench.InterruptsPerSec ?? 0:F0}"
                : "Unavailable (performance counters not accessible)";

            Console.WriteLine($"=== {AppBrand.DisplayName} 5-Metric Scientific Benchmark Baseline (Read-Only) ===");
            Console.WriteLine($"System: {sysInfo.SystemManufacturer} {sysInfo.SystemModel} | OS: {bench.Environment.OsVersion} ({bench.Environment.ProcessorArchitecture}, {bench.Environment.LogicalCoreCount} logical cores) | Power: {bench.PowerSourceLabel} | Duration: {bench.Environment.TotalMeasurementDurationMs} ms");
            Console.WriteLine($"1. QPC Read Cost                : Median={bench.QpcMedianNs:F1} ns | P95={bench.QpcP95Ns:F1} ns | P99={bench.QpcP99Ns:F1} ns (Warmup={bench.Environment.QpcWarmupBatches}, Batches={bench.Environment.QpcMeasuredBatches})");
            Console.WriteLine($"2. Timer Wakeup Jitter          : Method={bench.TimerMeasurementMethod} (Fallback={bench.UsedTimerFallback}) | Res={bench.TimerResolutionMs:F4} ms | Median={bench.TimerJitterMedianUs:F1} us | P95={bench.TimerJitterP95Us:F1} us | P99={bench.TimerJitterP99Us:F1} us | Max={bench.TimerJitterMaxUs:F1} us (Warmup={bench.Environment.TimerWarmupSamples}, Samples={bench.Environment.TimerMeasuredSamples})");
            Console.WriteLine($"3. Thread Dispatch Latency      : Median={bench.DispatchMedianUs:F1} us | P95={bench.DispatchP95Us:F1} us | P99={bench.DispatchP99Us:F1} us (Warmup={bench.Environment.DispatchWarmupRounds}, Rounds={bench.Environment.DispatchMeasuredRounds})");
            Console.WriteLine($"4. DPC & Interrupt Telemetry    : {dpcSummary}");
            Console.WriteLine($"5. Application Process CPU Over.: Median={bench.EffectiveAppProcessCpuOverheadPercent:F3}% (Max={bench.AppProcessCpuMaxPercent:F3}%, Samples={bench.Environment.AppCpuSampleCount}) | Power={bench.PowerSourceLabel}");
            Console.WriteLine("=== Architecture Alignment Matrix ===");
            foreach (var item in alignment)
                Console.WriteLine($"  - [{item.Verdict} / {item.EvidenceBasis}] {item.KnobName}: Detected={item.DetectedState} | OS Default={item.OsDefault} | Rec={item.Recommendation}");

            MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ARCH BENCHMARK FAILED: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunBackgroundCheckHeadlessAsync(bool dryRun)
    {
        if (dryRun)
        {
            try
            {
                AttachConsole(ATTACH_PARENT_PROCESS);
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch { }
        }

        using var catalog = new UpdateCatalogService();
        using var oem = new OemVendorService();
        var inventory = new HardwareInventoryService();
        var registryBackup = new RegistryBackupService();
        var msi = new MsiModeService(registryBackup);
        var inputLag = new InputLagTuningService(registryBackup);
        var scheduler = new SchedulerService();
        var runner = new DiagnosticRunnerService(inventory, catalog, oem, msi, inputLag, scheduler);

        try
        {
            var cfg = scheduler.LoadConfig();
            var appSettings = new AppSettingsService().Load();
            LocalizationService.Instance.SetLanguage(appSettings.LanguageCode);
            var loc = LocalizationService.Instance;
            var notifPrefs = appSettings.Notifications.Normalize();
            var summary = await runner.RunBackgroundCheckAsync(dryRun: dryRun).ConfigureAwait(false);

            if (dryRun)
            {
                using var tray = new TrayService();
                var severity = summary.MissingDevicesCount > 0
                    ? SentinelDriver.Core.Models.NotificationSeverity.Important
                    : SentinelDriver.Core.Models.NotificationSeverity.Info;
                var dispatch = tray.ShowPolicyAwareNotification(
                    $"{AppBrand.DisplayName} — {loc["Notif.BackgroundCheckTitle"]}",
                    loc.Format("Notif.BackgroundCheckBody", summary.UpdatesAvailableCount, summary.MissingDevicesCount),
                    SentinelDriver.Core.Models.NotificationCategory.DriverUpdates,
                    severity,
                    notifPrefs,
                    dryRunSuppressOsPopup: true);
                Console.WriteLine($"[BackgroundCheck DryRun] Drivers={summary.TotalDriversScanned} | Updates={summary.UpdatesAvailableCount} | Missing={summary.MissingDevicesCount} | NotifyOutcome={dispatch.Outcome} | Channel={dispatch.Channel} | SuppressReason={dispatch.SuppressReason}");
            }
            else if (cfg.ShowNotifications && (summary.UpdatesAvailableCount > 0 || summary.MissingDevicesCount > 0))
            {
                using var tray = new TrayService();
                var severity = summary.MissingDevicesCount > 0
                    ? SentinelDriver.Core.Models.NotificationSeverity.Important
                    : SentinelDriver.Core.Models.NotificationSeverity.Info;
                var dispatch = tray.ShowPolicyAwareNotification(
                    $"{AppBrand.DisplayName} — {loc["Notif.BackgroundCheckTitle"]}",
                    loc.Format("Notif.BackgroundCheckBody", summary.UpdatesAvailableCount, summary.MissingDevicesCount),
                    SentinelDriver.Core.Models.NotificationCategory.DriverUpdates,
                    severity,
                    notifPrefs,
                    dryRunSuppressOsPopup: false);
                if (dispatch.Channel == SentinelDriver.Core.Models.NotificationDeliveryChannel.TrayBalloonFallback)
                    await Task.Delay(4000).ConfigureAwait(false);
            }

            MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
            return 0;
        }
        catch (Exception ex)
        {
            if (dryRun) Console.Error.WriteLine($"BACKGROUND CHECK FAILED: {ex.Message}");
            return 1;
        }
    }
}

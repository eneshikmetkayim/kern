using System.Diagnostics;
using System.Text.Json;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Real, verifiable Before & After measurement engine (ZERO fake boost percentages).
/// Captures actual OS timer resolution, optional on-demand ~1s timer jitter micro-check,
/// MSI counts, RAM/Standby breakdown, DriverStore superseded metrics, and BCD anomalies.
/// Supports persisting PendingRebootBeforeSnapshot across reboots.
/// </summary>
public sealed class PerformanceSnapshotService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _pendingSnapshotPath;

    public PerformanceSnapshotService(string? pendingSnapshotPath = null)
    {
        _pendingSnapshotPath = string.IsNullOrWhiteSpace(pendingSnapshotPath)
            ? Path.Combine(SentinelPaths.BaseDataDir, "pending_perf_snapshot.json")
            : pendingSnapshotPath;
    }

    public async Task<PerformanceSnapshot> CaptureSnapshotAsync(
        string label,
        int msiEnabledCount,
        int msiEligibleCount,
        DriverCleanupScanReport? cleanupReport,
        BcdAuditReport? bcdAudit,
        StorageMediaClass storageClass = StorageMediaClass.NVMe,
        bool includeTimerJitterMicroCheck = false,
        CancellationToken ct = default)
    {
        var timer = InputLagTuningService.QueryTimerResolution();
        var mem = MemoryOptimizationService.ReadMemoryStatus(storageClass);

        double? jitterMedian = null;
        double? jitterP99 = null;
        if (includeTimerJitterMicroCheck)
        {
            (jitterMedian, jitterP99) = await MeasureTimerJitterMicroCheckAsync(ct).ConfigureAwait(false);
        }

        return new PerformanceSnapshot
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Label = label,
            TimerResolutionMs = timer.CurrentMs,
            TimerJitterMedianUs = jitterMedian,
            TimerJitterP99Us = jitterP99,
            MsiEnabledCount = msiEnabledCount,
            MsiEligibleCount = msiEligibleCount,
            TotalRamMb = mem.TotalMb,
            UsedRamMb = mem.UsedMb,
            StandbyRamMb = mem.StandbyMb,
            ModifiedRamMb = mem.ModifiedMb,
            FreeRamMb = mem.FreeMb,
            DriverStoreTotalMb = cleanupReport != null ? Math.Round(cleanupReport.TotalDriverStoreBytes / (1024.0 * 1024.0), 1) : 0,
            SupersededDriverCount = cleanupReport?.SupersededPackages.Count ?? 0,
            SupersededDriverMb = cleanupReport != null ? Math.Round(cleanupReport.SupersededTotalBytes / (1024.0 * 1024.0), 1) : 0,
            BcdAnomalyCount = bcdAudit?.Findings.Count ?? 0
        };
    }

    /// <summary>
    /// Lightweight ~1.0s on-demand micro-check measuring actual OS Sleep(1) wake delta (Median & P99 in microseconds).
    /// Triggered ONLY by explicit user button or Before/After capture — never runs in background!
    /// </summary>
    public static Task<(double MedianUs, double P99Us)> MeasureTimerJitterMicroCheckAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            const int targetDurationMs = 950;
            var samplesUs = new List<double>(128);
            var totalSw = Stopwatch.StartNew();
            var tickSw = new Stopwatch();

            while (totalSw.ElapsedMilliseconds < targetDurationMs && samplesUs.Count < 120)
            {
                ct.ThrowIfCancellationRequested();
                tickSw.Restart();
                Thread.Sleep(1);
                tickSw.Stop();
                double elapsedUs = tickSw.Elapsed.TotalMilliseconds * 1000.0;
                samplesUs.Add(elapsedUs);
            }

            if (samplesUs.Count == 0)
                return (0.0, 0.0);

            samplesUs.Sort();
            double median = samplesUs[samplesUs.Count / 2];
            int p99Idx = Math.Clamp((int)Math.Ceiling(samplesUs.Count * 0.99) - 1, 0, samplesUs.Count - 1);
            double p99 = samplesUs[p99Idx];

            return (Math.Round(median, 1), Math.Round(p99, 1));
        }, ct);
    }

    /// <summary>
    /// Pure Before -> After comparison calculator (100% unit-testable, strictly real deltas).
    /// </summary>
    public static PerformanceComparisonReport Compare(
        PerformanceSnapshot before,
        PerformanceSnapshot after,
        bool isPostRebootVerified = false)
    {
        var rows = new List<PerformanceDeltaRow>();

        // 1. Timer Resolution (lower is tighter)
        double timerDiff = Math.Round(after.TimerResolutionMs - before.TimerResolutionMs, 4);
        rows.Add(new PerformanceDeltaRow
        {
            MetricKey = "TimerResolution",
            MetricLabel = "Windows Zamanlayıcı Çözünürlüğü",
            BeforeText = $"{before.TimerResolutionMs:F4} ms",
            AfterText = $"{after.TimerResolutionMs:F4} ms",
            DeltaText = timerDiff == 0 ? "Değişmedi" : $"{(timerDiff > 0 ? "+" : "")}{timerDiff:F4} ms",
            IsImproved = timerDiff < -0.001,
            IsNeutral = Math.Abs(timerDiff) <= 0.001
        });

        // 2. Timer Jitter (if measured)
        if (before.TimerJitterMedianUs.HasValue && after.TimerJitterMedianUs.HasValue)
        {
            double jitDiff = Math.Round(after.TimerJitterMedianUs.Value - before.TimerJitterMedianUs.Value, 1);
            rows.Add(new PerformanceDeltaRow
            {
                MetricKey = "TimerJitter",
                MetricLabel = "Zamanlayıcı Sapması (Medyan / P99)",
                BeforeText = $"{before.TimerJitterMedianUs.Value:F0} µs / {before.TimerJitterP99Us ?? 0:F0} µs",
                AfterText = $"{after.TimerJitterMedianUs.Value:F0} µs / {after.TimerJitterP99Us ?? 0:F0} µs",
                DeltaText = Math.Abs(jitDiff) < 5 ? "Değişmedi" : $"{(jitDiff > 0 ? "+" : "")}{jitDiff:F0} µs",
                IsImproved = jitDiff < -20,
                IsNeutral = Math.Abs(jitDiff) <= 20
            });
        }

        // 3. MSI Enabled Devices (higher is better for eligible devices)
        if (before.MsiEligibleCount > 0 || after.MsiEligibleCount > 0)
        {
            int msiDiff = after.MsiEnabledCount - before.MsiEnabledCount;
            rows.Add(new PerformanceDeltaRow
            {
                MetricKey = "MsiEnabled",
                MetricLabel = "MSI Modu Etkin PCIe Aygıtı",
                BeforeText = $"{before.MsiEnabledCount} / {before.MsiEligibleCount}",
                AfterText = $"{after.MsiEnabledCount} / {after.MsiEligibleCount}",
                DeltaText = msiDiff == 0 ? "Değişmedi" : $"{(msiDiff > 0 ? "+" : "")}{msiDiff} aygıt",
                IsImproved = msiDiff > 0,
                IsNeutral = msiDiff == 0
            });
        }

        // 4. Standby & Free RAM
        double standbyDiff = Math.Round(after.StandbyRamMb - before.StandbyRamMb, 0);
        double freeDiff = Math.Round(after.FreeRamMb - before.FreeRamMb, 0);
        rows.Add(new PerformanceDeltaRow
        {
            MetricKey = "StandbyRam",
            MetricLabel = "Standby Önbelleği",
            BeforeText = $"{before.StandbyRamMb:F0} MB",
            AfterText = $"{after.StandbyRamMb:F0} MB",
            DeltaText = Math.Abs(standbyDiff) < 10 ? "Değişmedi" : $"{(standbyDiff > 0 ? "+" : "")}{standbyDiff:F0} MB",
            IsImproved = standbyDiff < -50,
            IsNeutral = Math.Abs(standbyDiff) <= 50
        });
        rows.Add(new PerformanceDeltaRow
        {
            MetricKey = "FreeRam",
            MetricLabel = "Boş Fiziksel RAM",
            BeforeText = $"{before.FreeRamMb:F0} MB",
            AfterText = $"{after.FreeRamMb:F0} MB",
            DeltaText = Math.Abs(freeDiff) < 10 ? "Değişmedi" : $"{(freeDiff > 0 ? "+" : "")}{freeDiff:F0} MB",
            IsImproved = freeDiff > 50,
            IsNeutral = Math.Abs(freeDiff) <= 50
        });

        // 5. Superseded DriverStore
        if (before.SupersededDriverCount > 0 || after.SupersededDriverCount > 0 || before.SupersededDriverMb > 0)
        {
            double mbDiff = Math.Round(after.SupersededDriverMb - before.SupersededDriverMb, 1);
            int cntDiff = after.SupersededDriverCount - before.SupersededDriverCount;
            rows.Add(new PerformanceDeltaRow
            {
                MetricKey = "SupersededDrivers",
                MetricLabel = "Eski DriverStore Paketleri",
                BeforeText = $"{before.SupersededDriverCount} paket ({before.SupersededDriverMb:F1} MB)",
                AfterText = $"{after.SupersededDriverCount} paket ({after.SupersededDriverMb:F1} MB)",
                DeltaText = cntDiff == 0 ? "Değişmedi" : $"{cntDiff} paket ({mbDiff:F1} MB)",
                IsImproved = cntDiff < 0 || mbDiff < -0.5,
                IsNeutral = cntDiff == 0 && Math.Abs(mbDiff) < 0.5
            });
        }

        // 6. BCD Anomalies
        int bcdDiff = after.BcdAnomalyCount - before.BcdAnomalyCount;
        rows.Add(new PerformanceDeltaRow
        {
            MetricKey = "BcdAnomalies",
            MetricLabel = "BCD Zamanlayıcı Anomalisi",
            BeforeText = $"{before.BcdAnomalyCount}",
            AfterText = $"{after.BcdAnomalyCount}",
            DeltaText = bcdDiff == 0 ? "Değişmedi" : $"{(bcdDiff > 0 ? "+" : "")}{bcdDiff}",
            IsImproved = bcdDiff < 0,
            IsNeutral = bcdDiff == 0
        });

        int improvedCount = rows.Count(r => r.IsImproved);
        string prefix = isPostRebootVerified ? "Yeniden Başlatma Sonrası Doğrulandı · " : "";
        string summary = improvedCount > 0
            ? $"{prefix}{improvedCount} gerçek metrikte ölçülebilir iyileşme doğrulandı."
            : $"{prefix}Önce ve Sonra anlık ölçümleri kaydedildi.";

        return new PerformanceComparisonReport
        {
            Before = before,
            After = after,
            IsPostRebootVerified = isPostRebootVerified,
            Rows = rows,
            SummaryText = summary
        };
    }

    public void SavePendingRebootBeforeSnapshot(PerformanceSnapshot snapshot)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_pendingSnapshotPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_pendingSnapshotPath, JsonSerializer.Serialize(snapshot, JsonOpts));
        }
        catch { }
    }

    public PerformanceSnapshot? LoadPendingRebootBeforeSnapshot()
    {
        try
        {
            if (File.Exists(_pendingSnapshotPath))
                return JsonSerializer.Deserialize<PerformanceSnapshot>(File.ReadAllText(_pendingSnapshotPath));
        }
        catch { }
        return null;
    }

    public void ClearPendingRebootBeforeSnapshot()
    {
        try
        {
            if (File.Exists(_pendingSnapshotPath))
                File.Delete(_pendingSnapshotPath);
        }
        catch { }
    }
}

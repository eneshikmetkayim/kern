using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// On-demand 5-metric scientific benchmark engine (~3 seconds when explicitly triggered; 0% CPU when idle).
/// Measures with explicit warm-up and multi-iteration percentiles (median, p95, p99):
/// (1) QPC read cost (ns),
/// (2) Timer wakeup jitter (us) with explicit High-Resolution Waitable Timer vs Thread.Sleep fallback disclosure,
/// (3) Foreground thread dispatch latency (us),
/// (4) Repeatedly sampled Windows DPC &amp; Interrupt telemetry (null/Unavailable if counters fail — never fake 0.00%),
/// (5) Application Process CPU Overhead (explicitly scoped to this process, NOT global system idle CPU).
/// </summary>
public sealed class ArchitectureBenchmarkService
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;

    private const int DefaultQpcWarmupBatches = 15;
    private const int DefaultQpcBatchesPerIteration = 80;
    private const int DefaultQpcIterations = 3;
    private const int DefaultQpcCallsPerBatch = 1000;

    private const int DefaultTimerWarmupSamples = 10;
    private const int DefaultTimerMeasuredSamples = 60;

    private const int DefaultDispatchWarmupRounds = 12;
    private const int DefaultDispatchMeasuredRounds = 60;

    private const int DefaultDpcSampleCount = 5;
    private const int DefaultAppCpuSampleCount = 3;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _baselinePath;

    public sealed record TimerWakeupMeasurement(
        TimerMeasurementMethod Method,
        bool UsedFallback,
        int WarmupSamples,
        int MeasuredSamples,
        double MedianUs,
        double P95Us,
        double P99Us,
        double MaxUs);

    public sealed record DpcTelemetryMeasurement(
        bool HasCounterTelemetry,
        int SampleCount,
        double? DpcMedianPercent,
        double? DpcMaxPercent,
        double? InterruptMedianPercent,
        double? InterruptMaxPercent,
        double? InterruptsPerSecMedian);

    public sealed record AppProcessCpuMeasurement(
        int SampleCount,
        double MedianPercent,
        double MaxPercent);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerEx(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public ArchitectureBenchmarkService(string? baselinePath = null)
    {
        _baselinePath = string.IsNullOrWhiteSpace(baselinePath)
            ? Path.Combine(SentinelPaths.BaseDataDir, "arch_benchmark_baseline.json")
            : baselinePath;
    }

    public Task<ArchitectureBenchmarkResult> RunFiveMetricBenchmarkAsync(
        string label = "Baseline (A)",
        CancellationToken ct = default)
    {
        return Task.Run(() => RunFiveMetricBenchmarkInternal(label, ct), ct);
    }

    private static ArchitectureBenchmarkResult RunFiveMetricBenchmarkInternal(string label, CancellationToken ct)
    {
        var totalSw = Stopwatch.StartNew();
        var (_, _, powerSource) = DynamicSystemProfiler.QueryPowerState();
        string powerLabel = FormatPowerSourceLabel(powerSource);

        // Metric 5 pre-sample: Application Process CPU Overhead across multiple settled windows BEFORE heavy benchmark work
        var appCpu = MeasureAppProcessCpuOverhead(sampleCount: DefaultAppCpuSampleCount, windowMs: 140, ct);

        // Metric 1: QPC Read Cost with explicit warmup + 3 iterations x 80 batches (240 timed batches)
        var (qpcMedianNs, qpcP95Ns, qpcP99Ns, qpcMeasuredBatches) = MeasureQpcReadCostNs(
            warmupBatches: DefaultQpcWarmupBatches,
            iterations: DefaultQpcIterations,
            batchesPerIteration: DefaultQpcBatchesPerIteration,
            callsPerBatch: DefaultQpcCallsPerBatch,
            ct);

        // Metric 2: Timer Wakeup Jitter with explicit warmup & High-Resolution Waitable Timer vs Thread.Sleep fallback disclosure
        var timerInfo = InputLagTuningService.QueryTimerResolution();
        var timerMeasurement = MeasureTimerWakeupJitterLive(
            warmupSamples: DefaultTimerWarmupSamples,
            measuredSamples: DefaultTimerMeasuredSamples,
            ct);

        // Metric 3: Foreground Thread Dispatch Latency with explicit warmup + 60 timed rounds
        var (dispMed, dispP95, dispP99) = MeasureForegroundDispatchLatencyUs(
            warmupRounds: DefaultDispatchWarmupRounds,
            measuredRounds: DefaultDispatchMeasuredRounds,
            ct);

        // Metric 4: Repeatedly sampled Windows DPC & Interrupt Performance Telemetry (null if unavailable)
        var dpc = SampleDpcAndInterruptTelemetry(
            sampleCount: DefaultDpcSampleCount,
            sampleIntervalMs: 80,
            readSingleSample: TryReadSingleDpcSampleWmi,
            ct);

        totalSw.Stop();

        var env = new BenchmarkEnvironmentMetadata
        {
            OsVersion = Environment.OSVersion.VersionString,
            OsBuild = Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture),
            ProcessorArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            LogicalCoreCount = Environment.ProcessorCount,
            PowerSource = powerSource,
            PowerSourceLabel = powerLabel,
            TimerMeasurementMethod = timerMeasurement.Method,
            UsedTimerFallback = timerMeasurement.UsedFallback,
            QpcWarmupBatches = DefaultQpcWarmupBatches,
            QpcMeasuredBatches = qpcMeasuredBatches,
            QpcCallsPerBatch = DefaultQpcCallsPerBatch,
            TimerWarmupSamples = timerMeasurement.WarmupSamples,
            TimerMeasuredSamples = timerMeasurement.MeasuredSamples,
            DispatchWarmupRounds = DefaultDispatchWarmupRounds,
            DispatchMeasuredRounds = DefaultDispatchMeasuredRounds,
            DpcSampleCount = dpc.SampleCount,
            AppCpuSampleCount = appCpu.SampleCount,
            TotalMeasurementDurationMs = totalSw.ElapsedMilliseconds
        };

        return new ArchitectureBenchmarkResult
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Label = label,
            PowerSource = powerSource,
            PowerSourceLabel = powerLabel,
            QpcMedianNs = qpcMedianNs,
            QpcP95Ns = qpcP95Ns,
            QpcP99Ns = qpcP99Ns,
            TimerResolutionMs = timerInfo.CurrentMs,
            TimerMeasurementMethod = timerMeasurement.Method,
            UsedTimerFallback = timerMeasurement.UsedFallback,
            TimerJitterMedianUs = timerMeasurement.MedianUs,
            TimerJitterP95Us = timerMeasurement.P95Us,
            TimerJitterP99Us = timerMeasurement.P99Us,
            TimerJitterMaxUs = timerMeasurement.MaxUs,
            DispatchMedianUs = dispMed,
            DispatchP95Us = dispP95,
            DispatchP99Us = dispP99,
            HasCounterTelemetry = dpc.HasCounterTelemetry,
            DpcSampleCount = dpc.SampleCount,
            DpcTimePercent = dpc.DpcMedianPercent,
            DpcTimeMaxPercent = dpc.DpcMaxPercent,
            InterruptTimePercent = dpc.InterruptMedianPercent,
            InterruptTimeMaxPercent = dpc.InterruptMaxPercent,
            InterruptsPerSec = dpc.InterruptsPerSecMedian,
            AppProcessCpuOverheadPercent = appCpu.MedianPercent,
            AppProcessCpuMaxPercent = appCpu.MaxPercent,
            IdleOverheadCpuPercent = appCpu.MedianPercent,
            Environment = env
        };
    }

    public static string FormatPowerSourceLabel(SystemPowerSource powerSource)
    {
        var loc = LocalizationService.Instance;
        return powerSource switch
        {
            SystemPowerSource.AcPower => loc["Arch.PowerAc"],
            SystemPowerSource.Battery => loc["Arch.PowerBattery"],
            SystemPowerSource.BatterySaver => loc["Arch.PowerSaver"],
            _ => loc["Arch.Unavailable"]
        };
    }

    public static string FormatTimerMethodLabel(TimerMeasurementMethod method)
    {
        var loc = LocalizationService.Instance;
        return method switch
        {
            TimerMeasurementMethod.HighResolutionWaitableTimer => loc["Arch.TimerMethodHighRes"],
            TimerMeasurementMethod.ThreadSleepFallback => loc["Arch.TimerMethodSleepFallback"],
            TimerMeasurementMethod.MixedFallback => loc["Arch.TimerMethodMixedFallback"],
            _ => loc["Arch.TimerMethodSleepFallback"]
        };
    }

    public static (double MedianNs, double P95Ns, double P99Ns, int MeasuredBatches) MeasureQpcReadCostNs(
        int warmupBatches,
        int iterations,
        int batchesPerIteration,
        int callsPerBatch,
        CancellationToken ct = default)
    {
        if (!QueryPerformanceFrequency(out long freq) || freq <= 0)
            freq = Stopwatch.Frequency;

        double nsPerTick = 1_000_000_000.0 / freq;
        int totalMeasured = Math.Max(1, iterations) * Math.Max(1, batchesPerIteration);
        var perCallNs = new List<double>(totalMeasured);

        // Explicit warm-up phase (results discarded)
        for (int w = 0; w < Math.Max(0, warmupBatches); w++)
        {
            ct.ThrowIfCancellationRequested();
            long wsink = 0;
            for (int i = 0; i < callsPerBatch; i++)
            {
                QueryPerformanceCounter(out long cur);
                wsink ^= cur;
            }
            if (wsink == -1) Thread.MemoryBarrier();
        }

        // Multiple timed measurement iterations
        for (int iter = 0; iter < Math.Max(1, iterations); iter++)
        {
            for (int b = 0; b < Math.Max(1, batchesPerIteration); b++)
            {
                ct.ThrowIfCancellationRequested();
                QueryPerformanceCounter(out long t0);
                long sink = 0;
                for (int i = 0; i < callsPerBatch; i++)
                {
                    QueryPerformanceCounter(out long cur);
                    sink ^= cur;
                }
                QueryPerformanceCounter(out long t1);
                if (sink == -1) Thread.MemoryBarrier();

                double batchNs = Math.Max(0.0, (t1 - t0) * nsPerTick);
                perCallNs.Add(batchNs / callsPerBatch);
            }
        }

        perCallNs.Sort();
        return (
            Math.Round(Percentile(perCallNs, 0.50), 1),
            Math.Round(Percentile(perCallNs, 0.95), 1),
            Math.Round(Percentile(perCallNs, 0.99), 1),
            perCallNs.Count);
    }

    private static TimerWakeupMeasurement MeasureTimerWakeupJitterLive(
        int warmupSamples,
        int measuredSamples,
        CancellationToken ct)
    {
        IntPtr hTimer = CreateWaitableTimerEx(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        try
        {
            return MeasureTimerWakeupJitterCore(
                warmupSamples,
                measuredSamples,
                tryHighResWait: () =>
                {
                    if (hTimer == IntPtr.Zero) return false;
                    long dueTime100Ns = -10_000L; // relative 1.0 ms
                    if (!SetWaitableTimer(hTimer, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false))
                        return false;
                    WaitForSingleObject(hTimer, 50);
                    return true;
                },
                fallbackWait: () => Thread.Sleep(1),
                ct);
        }
        finally
        {
            if (hTimer != IntPtr.Zero)
                CloseHandle(hTimer);
        }
    }

    /// <summary>
    /// Unit-testable timer wakeup jitter runner with explicit warm-up and fallback disclosure.
    /// </summary>
    public static TimerWakeupMeasurement MeasureTimerWakeupJitterCore(
        int warmupSamples,
        int measuredSamples,
        Func<bool> tryHighResWait,
        Action fallbackWait,
        CancellationToken ct = default)
    {
        const double targetUs = 1000.0; // 1.0 ms target wait
        int warmup = Math.Max(0, warmupSamples);
        int timed = Math.Max(1, measuredSamples);

        var overshootsUs = new List<double>(timed);
        int highResCount = 0;
        int fallbackCount = 0;
        var sw = new Stopwatch();

        for (int i = 0; i < warmup + timed; i++)
        {
            ct.ThrowIfCancellationRequested();
            sw.Restart();
            bool usedHighRes = tryHighResWait();
            if (!usedHighRes)
                fallbackWait();
            sw.Stop();

            if (i < warmup)
                continue; // Discard warm-up observations

            if (usedHighRes) highResCount++;
            else fallbackCount++;

            double actualUs = sw.Elapsed.TotalMilliseconds * 1000.0;
            overshootsUs.Add(Math.Max(0.0, actualUs - targetUs));
        }

        overshootsUs.Sort();
        var method = fallbackCount == 0
            ? TimerMeasurementMethod.HighResolutionWaitableTimer
            : highResCount == 0
                ? TimerMeasurementMethod.ThreadSleepFallback
                : TimerMeasurementMethod.MixedFallback;

        return new TimerWakeupMeasurement(
            Method: method,
            UsedFallback: fallbackCount > 0,
            WarmupSamples: warmup,
            MeasuredSamples: overshootsUs.Count,
            MedianUs: Math.Round(Percentile(overshootsUs, 0.50), 1),
            P95Us: Math.Round(Percentile(overshootsUs, 0.95), 1),
            P99Us: Math.Round(Percentile(overshootsUs, 0.99), 1),
            MaxUs: Math.Round(overshootsUs.Count > 0 ? overshootsUs[^1] : 0.0, 1));
    }

    public static (double MedianUs, double P95Us, double P99Us) MeasureForegroundDispatchLatencyUs(
        int warmupRounds,
        int measuredRounds,
        CancellationToken ct = default)
    {
        int warmup = Math.Max(0, warmupRounds);
        int rounds = Math.Max(1, measuredRounds);
        var latenciesUs = new List<double>(rounds);
        using var goEvent = new ManualResetEventSlim(false);
        using var doneEvent = new ManualResetEventSlim(false);
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        long signalTick = 0;
        long wakeTick = 0;
        double usPerTick = 1_000_000.0 / Stopwatch.Frequency;

        // Controlled brief background CPU load (1-2 low-priority threads) to exercise real scheduler dispatch
        int bgThreadsCount = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);
        var bgThreads = new List<Thread>(bgThreadsCount);
        for (int t = 0; t < bgThreadsCount; t++)
        {
            var bg = new Thread(() =>
            {
                double acc = 1.0;
                while (!stopCts.IsCancellationRequested)
                {
                    for (int k = 0; k < 2000; k++) acc = (acc * 1.000001) + 0.000001;
                    Thread.Yield();
                }
                if (acc < 0) Thread.MemoryBarrier();
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "KernBenchBgContention"
            };
            bg.Start();
            bgThreads.Add(bg);
        }

        var fgThread = new Thread(() =>
        {
            while (!stopCts.IsCancellationRequested)
            {
                try
                {
                    goEvent.Wait(stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                wakeTick = Stopwatch.GetTimestamp();
                goEvent.Reset();
                doneEvent.Set();
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "KernBenchFgReceiver"
        };
        fgThread.Start();

        try
        {
            for (int r = 0; r < warmup + rounds; r++)
            {
                ct.ThrowIfCancellationRequested();
                doneEvent.Reset();
                signalTick = Stopwatch.GetTimestamp();
                goEvent.Set();
                if (doneEvent.Wait(100, ct) && r >= warmup)
                {
                    double us = Math.Max(0.0, (wakeTick - signalTick) * usPerTick);
                    latenciesUs.Add(us);
                }
                Thread.SpinWait(400);
            }
        }
        finally
        {
            stopCts.Cancel();
            goEvent.Set();
            fgThread.Join(300);
            foreach (var bg in bgThreads) bg.Join(300);
        }

        if (latenciesUs.Count == 0)
            return (0.0, 0.0, 0.0);

        latenciesUs.Sort();
        return (
            Math.Round(Percentile(latenciesUs, 0.50), 1),
            Math.Round(Percentile(latenciesUs, 0.95), 1),
            Math.Round(Percentile(latenciesUs, 0.99), 1));
    }

    /// <summary>
    /// Samples Windows DPC &amp; Interrupt telemetry repeatedly across the window.
    /// Returns null percentages (NEVER fabricated 0.00%) when performance counters are unavailable.
    /// </summary>
    public static DpcTelemetryMeasurement SampleDpcAndInterruptTelemetry(
        int sampleCount,
        int sampleIntervalMs,
        Func<(bool Success, double DpcPct, double IntrPct, double IntrPerSec)> readSingleSample,
        CancellationToken ct = default)
    {
        int count = Math.Max(1, sampleCount);
        var dpcSamples = new List<double>(count);
        var intrSamples = new List<double>(count);
        var ipsSamples = new List<double>(count);

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sample = readSingleSample();
                if (sample.Success)
                {
                    dpcSamples.Add(sample.DpcPct);
                    intrSamples.Add(sample.IntrPct);
                    ipsSamples.Add(sample.IntrPerSec);
                }
            }
            catch { }

            if (i + 1 < count && sampleIntervalMs > 0)
                ct.WaitHandle.WaitOne(sampleIntervalMs);
        }

        if (dpcSamples.Count == 0)
        {
            return new DpcTelemetryMeasurement(
                HasCounterTelemetry: false,
                SampleCount: 0,
                DpcMedianPercent: null,
                DpcMaxPercent: null,
                InterruptMedianPercent: null,
                InterruptMaxPercent: null,
                InterruptsPerSecMedian: null);
        }

        dpcSamples.Sort();
        intrSamples.Sort();
        ipsSamples.Sort();

        return new DpcTelemetryMeasurement(
            HasCounterTelemetry: true,
            SampleCount: dpcSamples.Count,
            DpcMedianPercent: Math.Round(Percentile(dpcSamples, 0.50), 2),
            DpcMaxPercent: Math.Round(dpcSamples[^1], 2),
            InterruptMedianPercent: Math.Round(Percentile(intrSamples, 0.50), 2),
            InterruptMaxPercent: Math.Round(intrSamples[^1], 2),
            InterruptsPerSecMedian: Math.Round(Percentile(ipsSamples, 0.50), 0));
    }

    private static (bool Success, double DpcPct, double IntrPct, double IntrPerSec) TryReadSingleDpcSampleWmi()
    {
        try
        {
            using var s = new ManagementObjectSearcher(
                "SELECT PercentDPCTime, PercentInterruptTime, InterruptsPersec FROM Win32_PerfFormattedData_PerfOS_Processor WHERE Name = '_Total'");
            using var col = s.Get();
            foreach (ManagementBaseObject item in col)
            {
                using (item)
                {
                    if (item["PercentDPCTime"] == null || item["PercentInterruptTime"] == null)
                        return (false, 0, 0, 0);

                    double dpc = Convert.ToDouble(item["PercentDPCTime"], CultureInfo.InvariantCulture);
                    double intr = Convert.ToDouble(item["PercentInterruptTime"], CultureInfo.InvariantCulture);
                    double ips = item["InterruptsPersec"] != null
                        ? Convert.ToDouble(item["InterruptsPersec"], CultureInfo.InvariantCulture)
                        : 0.0;
                    return (true, dpc, intr, ips);
                }
            }
        }
        catch { }

        return (false, 0, 0, 0);
    }

    private static AppProcessCpuMeasurement MeasureAppProcessCpuOverhead(int sampleCount, int windowMs, CancellationToken ct)
    {
        var samples = new List<double>(Math.Max(1, sampleCount));
        try
        {
            using var proc = Process.GetCurrentProcess();
            for (int i = 0; i < Math.Max(1, sampleCount); i++)
            {
                ct.ThrowIfCancellationRequested();
                proc.Refresh();
                double t0 = proc.TotalProcessorTime.TotalMilliseconds;
                var sw = Stopwatch.StartNew();
                ct.WaitHandle.WaitOne(Math.Max(50, windowMs));
                sw.Stop();
                proc.Refresh();
                double t1 = proc.TotalProcessorTime.TotalMilliseconds;
                double wallMs = Math.Max(1.0, sw.Elapsed.TotalMilliseconds);
                double pct = (t1 - t0) / (wallMs * Environment.ProcessorCount) * 100.0;
                samples.Add(Math.Clamp(pct, 0.0, 100.0));
            }
        }
        catch { }

        if (samples.Count == 0)
            return new AppProcessCpuMeasurement(0, 0.0, 0.0);

        samples.Sort();
        return new AppProcessCpuMeasurement(
            SampleCount: samples.Count,
            MedianPercent: Math.Round(Percentile(samples, 0.50), 3),
            MaxPercent: Math.Round(samples[^1], 3));
    }

    /// <summary>
    /// Pure scientific A -> B comparison engine (100% unit-testable, explicit noise margin to prevent placebo).
    /// Handles fallback mismatches and unavailable telemetry honestly (never fakes 0.00%).
    /// </summary>
    public static ArchitectureAbComparison Compare(
        ArchitectureBenchmarkResult baselineA,
        ArchitectureBenchmarkResult candidateB)
    {
        var loc = LocalizationService.Instance;
        var rows = new List<AbMetricDeltaRow>();

        // 1. QPC Read Cost (lower is better; noise margin +/- 5 ns or 10%)
        rows.Add(BuildLowerIsBetterRow(
            "QpcCost",
            loc["Arch.MetricQpc"],
            baselineA.QpcMedianNs,
            candidateB.QpcMedianNs,
            $"{baselineA.QpcMedianNs:F1} ns / P99 {baselineA.QpcP99Ns:F1} ns",
            $"{candidateB.QpcMedianNs:F1} ns / P99 {candidateB.QpcP99Ns:F1} ns",
            "ns",
            absNoiseMargin: 5.0,
            relNoiseRatio: 0.10));

        // 2. Timer Wakeup Jitter (lower is better; disclose method mismatch if fallback differed!)
        bool timerMethodMismatch = baselineA.TimerMeasurementMethod != candidateB.TimerMeasurementMethod;
        string timerSuffixA = baselineA.UsedTimerFallback ? " [Fallback]" : "";
        string timerSuffixB = candidateB.UsedTimerFallback ? " [Fallback]" : "";
        if (timerMethodMismatch)
        {
            rows.Add(new AbMetricDeltaRow
            {
                MetricKey = "TimerJitter",
                MetricLabel = loc["Arch.MetricTimerJitter"],
                BaselineText = $"{baselineA.TimerJitterMedianUs:F1} µs / P99 {baselineA.TimerJitterP99Us:F1} µs{timerSuffixA}",
                CandidateText = $"{candidateB.TimerJitterMedianUs:F1} µs / P99 {candidateB.TimerJitterP99Us:F1} µs{timerSuffixB}",
                DeltaText = loc["Arch.MethodMismatch"],
                Verdict = AbBenchmarkVerdict.WithinNoise,
                VerdictBadge = loc["Arch.IncomparableBadge"]
            });
        }
        else
        {
            rows.Add(BuildLowerIsBetterRow(
                "TimerJitter",
                loc["Arch.MetricTimerJitter"],
                baselineA.TimerJitterMedianUs,
                candidateB.TimerJitterMedianUs,
                $"{baselineA.TimerJitterMedianUs:F1} µs / P99 {baselineA.TimerJitterP99Us:F1} µs{timerSuffixA}",
                $"{candidateB.TimerJitterMedianUs:F1} µs / P99 {candidateB.TimerJitterP99Us:F1} µs{timerSuffixB}",
                "µs",
                absNoiseMargin: 35.0,
                relNoiseRatio: 0.10));
        }

        // 3. Foreground Thread Dispatch Latency (lower is better; noise margin +/- 8 us or 12%)
        rows.Add(BuildLowerIsBetterRow(
            "ThreadDispatch",
            loc["Arch.MetricDispatch"],
            baselineA.DispatchMedianUs,
            candidateB.DispatchMedianUs,
            $"{baselineA.DispatchMedianUs:F1} µs / P99 {baselineA.DispatchP99Us:F1} µs",
            $"{candidateB.DispatchMedianUs:F1} µs / P99 {candidateB.DispatchP99Us:F1} µs",
            "µs",
            absNoiseMargin: 8.0,
            relNoiseRatio: 0.12));

        // 4. DPC & Interrupt Health (never fabricate 0.00% when counters are unavailable!)
        bool hasBothDpc = baselineA.HasCounterTelemetry && candidateB.HasCounterTelemetry &&
                          baselineA.DpcTimePercent.HasValue && baselineA.InterruptTimePercent.HasValue &&
                          candidateB.DpcTimePercent.HasValue && candidateB.InterruptTimePercent.HasValue;
        if (hasBothDpc)
        {
            double aSum = baselineA.DpcTimePercent!.Value + baselineA.InterruptTimePercent!.Value;
            double bSum = candidateB.DpcTimePercent!.Value + candidateB.InterruptTimePercent!.Value;
            rows.Add(BuildLowerIsBetterRow(
                "DpcInterrupt",
                loc["Arch.MetricDpc"],
                aSum,
                bSum,
                $"DPC {baselineA.DpcTimePercent.Value:F2}% · Intr {baselineA.InterruptTimePercent.Value:F2}% ({baselineA.InterruptsPerSec ?? 0:N0}/s)",
                $"DPC {candidateB.DpcTimePercent.Value:F2}% · Intr {candidateB.InterruptTimePercent.Value:F2}% ({candidateB.InterruptsPerSec ?? 0:N0}/s)",
                "%",
                absNoiseMargin: 1.0,
                relNoiseRatio: 0.15));
        }
        else
        {
            string unavailable = loc["Arch.Unavailable"];
            string textA = baselineA.HasCounterTelemetry && baselineA.DpcTimePercent.HasValue && baselineA.InterruptTimePercent.HasValue
                ? $"DPC {baselineA.DpcTimePercent.Value:F2}% · Intr {baselineA.InterruptTimePercent.Value:F2}%"
                : unavailable;
            string textB = candidateB.HasCounterTelemetry && candidateB.DpcTimePercent.HasValue && candidateB.InterruptTimePercent.HasValue
                ? $"DPC {candidateB.DpcTimePercent.Value:F2}% · Intr {candidateB.InterruptTimePercent.Value:F2}%"
                : unavailable;
            rows.Add(new AbMetricDeltaRow
            {
                MetricKey = "DpcInterrupt",
                MetricLabel = loc["Arch.MetricDpc"],
                BaselineText = textA,
                CandidateText = textB,
                DeltaText = unavailable,
                Verdict = AbBenchmarkVerdict.WithinNoise,
                VerdictBadge = unavailable
            });
        }

        // 5. Application Process CPU Overhead (explicitly NOT global system idle CPU!)
        double cpuA = baselineA.EffectiveAppProcessCpuOverheadPercent;
        double cpuB = candidateB.EffectiveAppProcessCpuOverheadPercent;
        rows.Add(BuildLowerIsBetterRow(
            "AppProcessCpuOverhead",
            loc["Arch.MetricAppCpu"],
            cpuA,
            cpuB,
            $"{cpuA:F3}% ({baselineA.PowerSourceLabel})",
            $"{cpuB:F3}% ({candidateB.PowerSourceLabel})",
            "%",
            absNoiseMargin: 0.25,
            relNoiseRatio: 0.20));

        int improved = rows.Count(r => r.Verdict == AbBenchmarkVerdict.Improved);
        int regressed = rows.Count(r => r.Verdict == AbBenchmarkVerdict.Regressed);

        AbBenchmarkVerdict overall;
        if (regressed > 0 && regressed >= improved)
            overall = AbBenchmarkVerdict.Regressed;
        else if (improved > 0 && regressed == 0)
            overall = AbBenchmarkVerdict.Improved;
        else if (improved > regressed)
            overall = AbBenchmarkVerdict.Improved;
        else
            overall = AbBenchmarkVerdict.WithinNoise;

        string verdictLabel = overall switch
        {
            AbBenchmarkVerdict.Improved => loc["Arch.VerdictImproved"],
            AbBenchmarkVerdict.Regressed => loc["Arch.VerdictRegressed"],
            _ => loc["Arch.VerdictWithinNoise"]
        };

        string summary = overall switch
        {
            AbBenchmarkVerdict.Improved => loc.Format("Arch.SummaryImproved", improved),
            AbBenchmarkVerdict.Regressed => loc.Format("Arch.SummaryRegressed", regressed),
            _ => loc["Arch.SummaryWithinNoise"]
        };

        return new ArchitectureAbComparison
        {
            BaselineA = baselineA,
            CandidateB = candidateB,
            OverallVerdict = overall,
            VerdictLabel = verdictLabel,
            SummaryText = summary,
            Rows = rows
        };
    }

    private static AbMetricDeltaRow BuildLowerIsBetterRow(
        string key,
        string label,
        double valA,
        double valB,
        string textA,
        string textB,
        string unit,
        double absNoiseMargin,
        double relNoiseRatio)
    {
        var loc = LocalizationService.Instance;
        double diff = Math.Round(valB - valA, 2);
        double threshold = Math.Max(absNoiseMargin, Math.Abs(valA) * relNoiseRatio);

        AbBenchmarkVerdict verdict;
        if (diff <= -threshold) verdict = AbBenchmarkVerdict.Improved;
        else if (diff >= threshold) verdict = AbBenchmarkVerdict.Regressed;
        else verdict = AbBenchmarkVerdict.WithinNoise;

        string badge = verdict switch
        {
            AbBenchmarkVerdict.Improved => loc["Arch.BadgeImproved"],
            AbBenchmarkVerdict.Regressed => loc["Arch.BadgeRegressed"],
            _ => loc["Arch.BadgeNoise"]
        };

        string deltaText = Math.Abs(diff) < 0.01
            ? "0"
            : $"{(diff > 0 ? "+" : "")}{diff:F1} {unit}";

        return new AbMetricDeltaRow
        {
            MetricKey = key,
            MetricLabel = label,
            BaselineText = textA,
            CandidateText = textB,
            DeltaText = deltaText,
            Verdict = verdict,
            VerdictBadge = badge
        };
    }

    public void SaveBaseline(ArchitectureBenchmarkResult baseline)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_baselinePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_baselinePath, JsonSerializer.Serialize(baseline, JsonOpts));
        }
        catch { }
    }

    public ArchitectureBenchmarkResult? LoadBaseline()
    {
        try
        {
            if (File.Exists(_baselinePath))
                return JsonSerializer.Deserialize<ArchitectureBenchmarkResult>(File.ReadAllText(_baselinePath));
        }
        catch { }
        return null;
    }

    public void ClearBaseline()
    {
        try
        {
            if (File.Exists(_baselinePath))
                File.Delete(_baselinePath);
        }
        catch { }
    }

    private static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        int idx = Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }
}

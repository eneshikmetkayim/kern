using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Evidence-based Windows 11 NT Kernel architecture alignment evaluator across BCD timers,
/// Hypervisor/VBS, GlobalTimerResolutionRequests, Win32PrioritySeparation, MMCSS, HAGS,
/// Power/CPPC2, and Storage TRIM / NTFS 8.3.
/// - Strictly separates DetectedState (confirmed observed fact), OsDefault, and Recommendation + EvidenceBasis.
/// - Preserves explicit RegistryReadState (Present / Missing / AccessDenied / InvalidType / ReadError)
///   and SystemProbeStatus (Confirmed / ElevationRequired / Unavailable / ParseError).
/// - Emits InformationalInconclusive whenever state is unconfirmed, inaccessible, or ambiguous —
///   NEVER generates false recommendations from missing/unreadable registry or BCD state!
/// </summary>
public sealed class ArchitectureAlignmentService
{
    private const string KernelSessionPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Kernel";
    private const string PriorityControlPath = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
    private const string MmcssPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string GraphicsDriversPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string FileSystemPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";

    private readonly IRegistryStateReader _registryReader;

    public ArchitectureAlignmentService(IRegistryStateReader? registryReader = null)
    {
        _registryReader = registryReader ?? WindowsRegistryStateReader.Default;
    }

    public sealed record KernelKnobState(
        RegistryReadResult<int> GlobalTimerResolutionRequests,
        RegistryReadResult<int> Win32PrioritySeparation,
        RegistryReadResult<int> MmcssSystemResponsiveness,
        RegistryReadResult<int> NetworkThrottlingIndex,
        RegistryReadResult<int> HagsMode,
        RegistryReadResult<int> NtfsDisableDeleteNotify,
        RegistryReadResult<int> NtfsDisable8dot3)
    {
        /// <summary>
        /// Convenience factory for explicit confirmed DWORD values (primarily for unit tests).
        /// </summary>
        public static KernelKnobState FromConfirmedValues(
            int globalTimerResolutionRequests,
            int win32PrioritySeparation,
            int mmcssSystemResponsiveness,
            int networkThrottlingIndex,
            int hagsMode,
            int ntfsDisableDeleteNotify,
            int ntfsDisable8dot3) => new(
                RegistryReadResult<int>.Present(globalTimerResolutionRequests, RegistryValueKind.DWord),
                RegistryReadResult<int>.Present(win32PrioritySeparation, RegistryValueKind.DWord),
                RegistryReadResult<int>.Present(mmcssSystemResponsiveness, RegistryValueKind.DWord),
                RegistryReadResult<int>.Present(networkThrottlingIndex, RegistryValueKind.DWord),
                RegistryReadResult<int>.Present(hagsMode, RegistryValueKind.DWord),
                RegistryReadResult<int>.Present(ntfsDisableDeleteNotify, RegistryValueKind.DWord),
                RegistryReadResult<int>.Present(ntfsDisable8dot3, RegistryValueKind.DWord));
    }

    public KernelKnobState ReadLiveKernelKnobs() => ReadLiveKernelKnobs(_registryReader);

    public static KernelKnobState ReadLiveKernelKnobs(IRegistryStateReader? reader = null)
    {
        var r = reader ?? WindowsRegistryStateReader.Default;
        return new KernelKnobState(
            GlobalTimerResolutionRequests: r.ReadDword(RegistryHive.LocalMachine, KernelSessionPath, "GlobalTimerResolutionRequests"),
            Win32PrioritySeparation: r.ReadDword(RegistryHive.LocalMachine, PriorityControlPath, "Win32PrioritySeparation"),
            MmcssSystemResponsiveness: r.ReadDword(RegistryHive.LocalMachine, MmcssPath, "SystemResponsiveness"),
            NetworkThrottlingIndex: r.ReadDword(RegistryHive.LocalMachine, MmcssPath, "NetworkThrottlingIndex"),
            HagsMode: r.ReadDword(RegistryHive.LocalMachine, GraphicsDriversPath, "HwSchMode"),
            NtfsDisableDeleteNotify: r.ReadDword(RegistryHive.LocalMachine, FileSystemPath, "NtfsDisableDeleteNotify"),
            NtfsDisable8dot3: r.ReadDword(RegistryHive.LocalMachine, FileSystemPath, "NtfsDisable8dot3NameCreation"));
    }

    public IReadOnlyList<ArchitectureAlignmentItem> EvaluateLive(
        DynamicSystemProfile profile,
        BcdAuditReport bcdAudit)
    {
        var knobs = ReadLiveKernelKnobs(_registryReader);
        return Evaluate(profile, bcdAudit, knobs);
    }

    public static IReadOnlyList<ArchitectureAlignmentItem> Evaluate(
        DynamicSystemProfile profile,
        BcdAuditReport bcdAudit,
        KernelKnobState knobs)
    {
        var items = new List<ArchitectureAlignmentItem>();

        // 1. Clock Source & BCD Timer Policy (Invariant TSC vs HPET/RTC/DynamicTick)
        items.Add(EvaluateBcdClockSource(bcdAudit));

        // 2. Hypervisor / VBS & WSL2/Docker Platform Dependency
        items.Add(EvaluateHypervisorVbs(profile, bcdAudit));

        // 3. GlobalTimerResolutionRequests (Windows 11 22H2+ per-process vs global floor)
        items.Add(EvaluateGlobalTimerResolution(knobs.GlobalTimerResolutionRequests));

        // 4. Win32PrioritySeparation (Scheduler Quantum)
        items.Add(EvaluateWin32PrioritySeparation(knobs.Win32PrioritySeparation));

        // 5. MMCSS SystemResponsiveness & NetworkThrottlingIndex
        items.Add(EvaluateMmcss(knobs.MmcssSystemResponsiveness, knobs.NetworkThrottlingIndex));

        // 6. WDDM Hardware-Accelerated GPU Scheduling (HAGS)
        items.Add(EvaluateHags(profile, knobs.HagsMode));

        // 7. Power Plan & CPPC2 Scheduler Alignment
        items.Add(EvaluatePowerAndCppc2(profile));

        // 8. Storage TRIM & NTFS 8.3 Alignment
        items.Add(EvaluateStorageTrimAnd8dot3(profile, knobs.NtfsDisableDeleteNotify, knobs.NtfsDisable8dot3));

        return items;
    }

    private static ArchitectureAlignmentItem EvaluateBcdClockSource(BcdAuditReport bcdAudit)
    {
        const string osDefault = "No legacy timer overrides (native Invariant TSC & dynamic tick)";
        const string applicability = "Applies to modern x64 systems with hardware Invariant TSC running Windows 10/11.";
        const string tradeOffs = "Forcing HPET/RTC/disabledynamictick typically increases QPC read latency, interrupt wakeups, and idle power draw; exceptions are rare firmware/TSC-drift diagnostic scenarios.";

        if (!bcdAudit.Success || bcdAudit.ProbeStatus != SystemProbeStatus.Confirmed)
        {
            string detected = bcdAudit.ProbeStatus switch
            {
                SystemProbeStatus.ElevationRequired => "Unconfirmed — Administrator (UAC) elevation required to read BCD",
                SystemProbeStatus.ParseError => "Unconfirmed — BCD output could not be parsed cleanly",
                _ => "Unavailable — bcdedit query did not succeed"
            };
            return BuildItem(
                knobKey: "Bcd_ClockSource",
                category: "Kernel Timer",
                knobName: "Clock Source & BCD (Invariant TSC)",
                detectedState: detected,
                osDefault: osDefault,
                recommendation: "Informational: Run elevated to inspect BCD timer flags before making any conclusion.",
                verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
                evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
                applicability: applicability,
                tradeOffs: tradeOffs,
                probeStatus: bcdAudit.ProbeStatus,
                actionHint: bcdAudit.RequiresElevation ? "Run as Administrator (UAC) to confirm BCD state." : "");
        }

        bool hasConflict = !bcdAudit.IsHealthyNativeTsc && bcdAudit.Findings.Count > 0;
        string state = hasConflict
            ? $"Overrides detected: {string.Join(", ", bcdAudit.Findings.Select(f => $"{f.Key}={f.RawValue}"))}"
            : "Confirmed: Native Invariant TSC (no legacy timer overrides in BCD)";
        string rec = hasConflict
            ? "Consider restoring native Windows 11 TSC defaults (with BCD export backup) and verifying QPC/jitter via A/B benchmark unless a specific platform workaround requires these flags."
            : "Keep native OS default; no legacy BCD timer overrides are active.";

        return BuildItem(
            knobKey: "Bcd_ClockSource",
            category: "Kernel Timer",
            knobName: "Clock Source & BCD (Invariant TSC)",
            detectedState: state,
            osDefault: osDefault,
            recommendation: rec,
            verdict: hasConflict ? ArchitectureAlignmentVerdict.ConflictsWithArchitecture : ArchitectureAlignmentVerdict.Aligned,
            evidenceBasis: ArchitectureEvidenceBasis.ConfirmedFact,
            applicability: applicability,
            tradeOffs: tradeOffs,
            probeStatus: SystemProbeStatus.Confirmed,
            actionHint: hasConflict ? "Restore native TSC defaults with automatic BCD backup in Latency & Windows." : "");
    }

    private static ArchitectureAlignmentItem EvaluateHypervisorVbs(DynamicSystemProfile profile, BcdAuditReport bcdAudit)
    {
        const string osDefault = "Auto (when virtualization / VBS / HVCI is enabled)";
        const string applicability = "Applies to systems with WSL2, Docker Desktop, Windows Sandbox, Hyper-V, or VBS/HVCI security features.";
        const string tradeOffs = "VBS/HVCI strengthens kernel code integrity; disabling hypervisor breaks WSL2/Docker and lowers security posture, with performance impact heavily dependent on CPU generation and workload.";

        bool wslLocked = profile.HasWslOrDocker;
        bool bcdConfirmed = bcdAudit.Success && bcdAudit.ProbeStatus == SystemProbeStatus.Confirmed;
        string hvRaw = bcdAudit.HypervisorLaunchType;
        bool hasExplicitHv = !string.IsNullOrWhiteSpace(hvRaw) && hvRaw != "-";

        if (wslLocked)
        {
            string detected = bcdConfirmed && hasExplicitHv
                ? $"hypervisorlaunchtype={hvRaw} (WSL2/Docker detected)"
                : "WSL2 / Docker detected (BCD value requires elevation to read directly)";
            return BuildItem(
                knobKey: "Hypervisor_Vbs",
                category: "Virtualization",
                knobName: "Hypervisor / VBS (hypervisorlaunchtype)",
                detectedState: detected,
                osDefault: osDefault,
                recommendation: "Keep enabled (platform constraint): disabling hypervisorlaunchtype breaks WSL2 and Docker Desktop.",
                verdict: ArchitectureAlignmentVerdict.LockedByPlatformDependency,
                evidenceBasis: ArchitectureEvidenceBasis.PlatformConstraint,
                applicability: applicability,
                tradeOffs: tradeOffs,
                probeStatus: bcdConfirmed ? SystemProbeStatus.Confirmed : bcdAudit.ProbeStatus,
                isLocked: true,
                actionHint: "Locked due to WSL2/Docker platform dependency.");
        }

        if (!bcdConfirmed)
        {
            return BuildItem(
                knobKey: "Hypervisor_Vbs",
                category: "Virtualization",
                knobName: "Hypervisor / VBS (hypervisorlaunchtype)",
                detectedState: "Unconfirmed — Administrator (UAC) elevation required to inspect hypervisorlaunchtype",
                osDefault: osDefault,
                recommendation: "Informational: Elevate to confirm BCD hypervisor state; preserve Windows security defaults unless benchmarking a specific isolated workload.",
                verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
                evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
                applicability: applicability,
                tradeOffs: tradeOffs,
                probeStatus: bcdAudit.ProbeStatus);
        }

        return BuildItem(
            knobKey: "Hypervisor_Vbs",
            category: "Virtualization",
            knobName: "Hypervisor / VBS (hypervisorlaunchtype)",
            detectedState: hasExplicitHv ? $"Confirmed: hypervisorlaunchtype={hvRaw}" : "Confirmed: Not explicitly overridden in BCD",
            osDefault: osDefault,
            recommendation: "Keep system policy unless specific virtualization or benchmarked workload requirements dictate otherwise.",
            verdict: ArchitectureAlignmentVerdict.Aligned,
            evidenceBasis: ArchitectureEvidenceBasis.ConfirmedFact,
            applicability: applicability,
            tradeOffs: tradeOffs,
            probeStatus: SystemProbeStatus.Confirmed);
    }

    private static ArchitectureAlignmentItem EvaluateGlobalTimerResolution(RegistryReadResult<int> reg)
    {
        const string osDefault = "0 / Missing (per-process timer isolation on Windows 11 22H2+)";
        const string applicability = "Applies to Windows 11 22H2 and newer when running games or media apps that expect legacy global timer resolution behavior.";
        const string tradeOffs = "Value 1 restores legacy system-wide timer floors which can increase idle power consumption and laptop battery drain; value 0 preserves power efficiency.";

        if (reg.IsUnreadable)
        {
            return BuildUnreadableRegistryItem(
                "GlobalTimerResolutionRequests", "Kernel Timer", "GlobalTimerResolutionRequests (Win11 22H2+)",
                reg, osDefault, applicability, tradeOffs);
        }

        string detected = reg.IsMissing
            ? "Missing (OS default 0 — per-process timer isolation applies)"
            : reg.Value == 1
                ? "Explicitly set: 1 (global timer floor active)"
                : $"Explicitly set: {reg.Value} (per-process timer isolation)";

        return BuildItem(
            knobKey: "GlobalTimerResolutionRequests",
            category: "Kernel Timer",
            knobName: "GlobalTimerResolutionRequests (Win11 22H2+)",
            detectedState: detected,
            osDefault: osDefault,
            recommendation: "Not universally optimal: keep OS default (0) for power efficiency, or validate value 1 via A/B timer jitter & application workload testing before retaining.",
            verdict: ArchitectureAlignmentVerdict.RecommendedForAbTest,
            evidenceBasis: ArchitectureEvidenceBasis.BenchmarkObservation,
            applicability: applicability,
            tradeOffs: tradeOffs,
            registryState: reg.State,
            actionHint: "Toggle with atomic backup and verify with A/B benchmark (reboot required).");
    }

    private static ArchitectureAlignmentItem EvaluateWin32PrioritySeparation(RegistryReadResult<int> reg)
    {
        const string osDefault = "0x02 (Windows client default scheduler quantum)";
        const string applicability = "Applies to interactive desktop, gaming, and real-time audio workloads versus sustained background multi-tasking.";
        const string tradeOffs = "Short foreground-biased quanta (e.g. 0x26 / 0x28) may alter responsiveness under contention while potentially reducing background batch throughput; no single value is universally optimal.";

        if (reg.IsUnreadable)
        {
            return BuildUnreadableRegistryItem(
                "Win32PrioritySeparation", "CPU Scheduler", "Win32PrioritySeparation (Quantum Policy)",
                reg, osDefault, applicability, tradeOffs);
        }

        string detected = reg.IsMissing
            ? "Missing (OS default 0x02 applies)"
            : $"Explicitly set: {InputLagTuningService.FormatPrioritySeparation(reg.Value)}";

        int effective = reg.IsPresent ? reg.Value : 0x02;
        string rec = effective == 0x02
            ? "OS default (0x02) is safe for general workloads; compare 0x26 or 0x28 with the A/B thread dispatch benchmark if testing foreground latency."
            : "Custom quantum active; validate with the A/B thread dispatch benchmark and revert to 0x02 if regressions occur.";

        return BuildItem(
            knobKey: "Win32PrioritySeparation",
            category: "CPU Scheduler",
            knobName: "Win32PrioritySeparation (Quantum Policy)",
            detectedState: detected,
            osDefault: osDefault,
            recommendation: rec,
            verdict: ArchitectureAlignmentVerdict.RecommendedForAbTest,
            evidenceBasis: ArchitectureEvidenceBasis.BenchmarkObservation,
            applicability: applicability,
            tradeOffs: tradeOffs,
            registryState: reg.State,
            actionHint: "Compare 0x02 / 0x26 / 0x28 with atomic backup in Latency & Windows.");
    }

    private static ArchitectureAlignmentItem EvaluateMmcss(
        RegistryReadResult<int> sysResp,
        RegistryReadResult<int> netThrottle)
    {
        const string osDefault = "SystemResponsiveness=20 · NetworkThrottlingIndex=10";
        const string applicability = "Applies to workloads using Windows MMCSS (games, low-latency audio/DAW, media playback) under background CPU or network load.";
        const string tradeOffs = "Lower SystemResponsiveness allocates less CPU reserve to low-priority background tasks; disabling NetworkThrottlingIndex can increase CPU overhead during sustained heavy network transfers.";

        if (sysResp.IsUnreadable || netThrottle.IsUnreadable)
        {
            var errReg = sysResp.IsUnreadable ? sysResp : netThrottle;
            return BuildUnreadableRegistryItem(
                "Mmcss_Responsiveness", "Multimedia & Network", "MMCSS SystemResponsiveness & NetworkThrottling",
                errReg, osDefault, applicability, tradeOffs);
        }

        string respText = sysResp.IsMissing ? "Missing (OS default 20)" : $"Explicit {sysResp.Value}";
        string netText = netThrottle.IsMissing ? "Missing (OS default 10)" : $"Explicit {FormatNetThrottle(netThrottle.Value)}";
        int effResp = sysResp.IsPresent ? sysResp.Value : 20;

        return BuildItem(
            knobKey: "Mmcss_Responsiveness",
            category: "Multimedia & Network",
            knobName: "MMCSS SystemResponsiveness & NetworkThrottling",
            detectedState: $"Responsiveness={respText} · NetThrottle={netText}",
            osDefault: osDefault,
            recommendation: effResp <= 10
                ? "Custom MMCSS reservation active; keep only if A/B latency and multimedia stability meet your workload needs."
                : "OS defaults are safe for general use; test SystemResponsiveness=10 via A/B comparison if gaming/audio contention is observed.",
            verdict: ArchitectureAlignmentVerdict.RecommendedForAbTest,
            evidenceBasis: ArchitectureEvidenceBasis.BenchmarkObservation,
            applicability: applicability,
            tradeOffs: tradeOffs,
            registryState: sysResp.IsPresent ? sysResp.State : netThrottle.State);
    }

    private static ArchitectureAlignmentItem EvaluateHags(DynamicSystemProfile profile, RegistryReadResult<int> hags)
    {
        const string osDefault = "2 (Enabled on supported WDDM 2.7+ GPUs on Windows 11; 1 = Disabled)";
        const string applicability = "Requires WDDM 2.7+ GPU driver and supported GPU. Required for NVIDIA DLSS 3 Frame Generation on RTX 40+ GPUs.";
        const string tradeOffs = "Impact is GPU-, driver-, and workload-dependent: HAGS can help frame-generation workflows, while some streaming, capture, VR, or older titles perform better with HAGS off. Verify with A/B testing.";

        if (hags.IsUnreadable)
        {
            return BuildUnreadableRegistryItem(
                "Wddm_Hags", "WDDM Graphics", "Hardware-Accelerated GPU Scheduling (HAGS)",
                hags, osDefault, applicability, tradeOffs);
        }

        string detected = hags.IsMissing
            ? "Missing (OS/driver default applies — varies by GPU and WDDM driver)"
            : hags.Value == 2
                ? "Explicitly set: 2 (Enabled)"
                : $"Explicitly set: {hags.Value} (Disabled)";

        if (hags.IsMissing && !profile.HasNvidiaGpu && !profile.HasAmdGpu && !profile.HasIntelGpu)
        {
            return BuildItem(
                knobKey: "Wddm_Hags",
                category: "WDDM Graphics",
                knobName: "Hardware-Accelerated GPU Scheduling (HAGS)",
                detectedState: detected,
                osDefault: osDefault,
                recommendation: "Informational: GPU topology/driver HAGS capability could not be confirmed; evaluate after confirming GPU driver state.",
                verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
                evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
                applicability: applicability,
                tradeOffs: tradeOffs,
                registryState: hags.State);
        }

        bool hasModernGpu = profile.HasNvidiaGpu || profile.HasAmdGpu;
        string rec = hasModernGpu
            ? "Workload- and driver-dependent: keep Enabled (2) if using RTX 40+ Frame Generation, or A/B test Enabled vs Disabled for VR/capture/game frame-time consistency."
            : "Integrated/unspecified GPU: evaluate with A/B testing; leave at OS/driver default unless a measurable improvement is confirmed.";

        return BuildItem(
            knobKey: "Wddm_Hags",
            category: "WDDM Graphics",
            knobName: "Hardware-Accelerated GPU Scheduling (HAGS)",
            detectedState: detected,
            osDefault: osDefault,
            recommendation: rec,
            verdict: ArchitectureAlignmentVerdict.RecommendedForAbTest,
            evidenceBasis: ArchitectureEvidenceBasis.BenchmarkObservation,
            applicability: applicability,
            tradeOffs: tradeOffs,
            registryState: hags.State);
    }

    private static ArchitectureAlignmentItem EvaluatePowerAndCppc2(DynamicSystemProfile profile)
    {
        const string osDefault = "Balanced (381b4222-f694-41f0-9685-ff5bb260df2e — Windows 11 default power plan)";
        const string applicability = "Depends on CPU vendor/generation (AMD CPPC2 preferred cores, Intel Thread Director), OEM firmware/power slider, and AC vs battery operation.";
        const string tradeOffs = "High/Ultimate Performance can reduce core parking latency on some workloads at the cost of higher idle power, heat, and battery drain; Balanced often pairs better with AMD CPPC2 and Modern Standby on laptops.";

        // Resolve classification strictly from stable Windows Power Scheme GUID whenever available.
        var guidKind = profile.ActivePowerPlanKind != PowerPlanKind.Unknown
            ? profile.ActivePowerPlanKind
            : PowerPlanService.ClassifySchemeGuid(profile.ActivePowerPlanGuid);

        bool hasConfirmedGuid = !string.IsNullOrWhiteSpace(profile.ActivePowerPlanGuid) &&
                                guidKind != PowerPlanKind.Unknown &&
                                profile.ActivePowerPlanProbeStatus != SystemProbeStatus.Unavailable;

        // Backwards compatibility for synthetic callers/tests that set ActivePowerPlanName without a GUID
        bool hasLegacyNameOnly = !hasConfirmedGuid &&
                                 !string.IsNullOrWhiteSpace(profile.ActivePowerPlanName) &&
                                 profile.ActivePowerPlanProbeStatus != SystemProbeStatus.Unavailable;

        if (!hasConfirmedGuid && !hasLegacyNameOnly)
        {
            return BuildItem(
                knobKey: "Power_Cppc2",
                category: "Power & CPPC2",
                knobName: "Windows Power Plan & CPPC2 Alignment",
                detectedState: "Unavailable — active Windows power scheme GUID could not be queried via powrprof.dll",
                osDefault: osDefault,
                recommendation: "Informational: Refresh power plan inspection before evaluating CPPC2/power-plan alignment.",
                verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
                evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
                applicability: applicability,
                tradeOffs: tradeOffs,
                probeStatus: SystemProbeStatus.Unavailable);
        }

        string displayName = !string.IsNullOrWhiteSpace(profile.ActivePowerPlanName)
            ? profile.ActivePowerPlanName
            : PowerPlanService.FormatKindLabel(guidKind);

        string detectedText = hasConfirmedGuid
            ? $"Confirmed: {displayName} ({profile.ActivePowerPlanGuid}) [{PowerPlanService.FormatKindLabel(guidKind)}]"
            : $"Confirmed: {displayName}";

        // Unknown OEM / custom GUID: preserve GUID + friendly name and stay strictly InformationalInconclusive!
        if (hasConfirmedGuid && guidKind == PowerPlanKind.CustomOrOem)
        {
            return BuildItem(
                knobKey: "Power_Cppc2",
                category: "Power & CPPC2",
                knobName: "Windows Power Plan & CPPC2 Alignment",
                detectedState: detectedText,
                osDefault: osDefault,
                recommendation: "Informational: OEM or custom Windows power scheme detected; compare against standard Balanced (381b4222-f694-41f0-9685-ff5bb260df2e) via A/B benchmark because custom scheme policies cannot be inferred from GUID alone.",
                verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
                evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
                applicability: applicability,
                tradeOffs: tradeOffs,
                probeStatus: SystemProbeStatus.Confirmed);
        }

        bool isAmd = profile.CpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        bool isBalanced = hasConfirmedGuid
            ? guidKind == PowerPlanKind.Balanced
            : profile.ActivePowerPlanName.Equals("Balanced", StringComparison.OrdinalIgnoreCase);

        if (isAmd)
        {
            return BuildItem(
                knobKey: "Power_Cppc2",
                category: "Power & CPPC2",
                knobName: "Windows Power Plan & CPPC2 Alignment",
                detectedState: detectedText,
                osDefault: osDefault,
                recommendation: isBalanced
                    ? "Balanced is generally well-suited for AMD Ryzen CPPC2 preferred-core boost and laptop power efficiency; OEM power modes and specific AC workloads should still be verified via A/B measurement."
                    : "Non-Balanced plan active on AMD CPU: compare against Balanced via A/B benchmark and check idle power/thermals, as Ryzen CPPC2 behavior depends on chipset drivers and OEM firmware.",
                verdict: isBalanced ? ArchitectureAlignmentVerdict.Aligned : ArchitectureAlignmentVerdict.RecommendedForAbTest,
                evidenceBasis: isBalanced ? ArchitectureEvidenceBasis.ConfirmedFact : ArchitectureEvidenceBasis.BenchmarkObservation,
                applicability: applicability,
                tradeOffs: tradeOffs,
                probeStatus: SystemProbeStatus.Confirmed);
        }

        return BuildItem(
            knobKey: "Power_Cppc2",
            category: "Power & CPPC2",
            knobName: "Windows Power Plan & CPPC2 Alignment",
            detectedState: detectedText,
            osDefault: osDefault,
            recommendation: "Workload- and power-source dependent: Balanced is recommended on battery; on AC, compare Balanced vs High Performance with A/B metrics for your workload.",
            verdict: isBalanced ? ArchitectureAlignmentVerdict.Aligned : ArchitectureAlignmentVerdict.RecommendedForAbTest,
            evidenceBasis: ArchitectureEvidenceBasis.BenchmarkObservation,
            applicability: applicability,
            tradeOffs: tradeOffs,
            probeStatus: SystemProbeStatus.Confirmed);
    }

    private static ArchitectureAlignmentItem EvaluateStorageTrimAnd8dot3(
        DynamicSystemProfile profile,
        RegistryReadResult<int> trimDisabled,
        RegistryReadResult<int> disable8dot3)
    {
        const string osDefault = "NtfsDisableDeleteNotify=0/Missing (TRIM enabled) · NtfsDisable8dot3NameCreation=2 (per-volume)";
        const string applicability = "TRIM/UNMAP applies to SSD/NVMe drives (not applicable to traditional CMR HDDs). Disabling NTFS 8.3 short names mainly affects directories with very high file counts and should be avoided if legacy 16-bit/DOS-path software is used.";
        const string tradeOffs = "TRIM/UNMAP informs the SSD controller of unallocated blocks to aid garbage collection and sustained write performance; actual impact depends on drive controller, over-provisioning, and write workload. Disabling 8.3 reduces metadata overhead on new files at the cost of legacy 8.3 path compatibility.";

        if (trimDisabled.IsUnreadable || disable8dot3.IsUnreadable)
        {
            var errReg = trimDisabled.IsUnreadable ? trimDisabled : disable8dot3;
            return BuildUnreadableRegistryItem(
                "Storage_Trim", "Storage I/O", "SSD/NVMe TRIM & NTFS 8.3 Policy",
                errReg, osDefault, applicability, tradeOffs);
        }

        bool trimEffectivelyEnabled = trimDisabled.IsMissing || trimDisabled.Value == 0;
        string trimText = trimDisabled.IsMissing
            ? "Missing (OS default 0 — TRIM enabled)"
            : trimDisabled.Value == 0
                ? "Explicitly 0 (TRIM enabled)"
                : $"Explicitly {trimDisabled.Value} (TRIM disabled)";

        string shortNameText = disable8dot3.IsMissing
            ? "Missing (OS default 2 — per-volume)"
            : disable8dot3.Value == 1
                ? "Explicitly 1 (Disabled globally)"
                : $"Explicitly {disable8dot3.Value} (Enabled/per-volume)";

        string detected = $"TRIM: {trimText} · NTFS 8.3: {shortNameText}";

        if (profile.PrimaryStorageClass == StorageMediaClass.Unknown)
        {
            return BuildItem(
                knobKey: "Storage_Trim",
                category: "Storage I/O",
                knobName: "SSD/NVMe TRIM & NTFS 8.3 Policy",
                detectedState: $"{detected} (primary storage media class unconfirmed)",
                osDefault: osDefault,
                recommendation: "Informational: Primary drive media type (SSD vs HDD) is unconfirmed; verify disk class before changing TRIM/NTFS policies.",
                verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
                evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
                applicability: applicability,
                tradeOffs: tradeOffs,
                registryState: trimDisabled.State,
                probeStatus: SystemProbeStatus.Unavailable);
        }

        bool isSsd = profile.PrimaryStorageClass is StorageMediaClass.NVMe or StorageMediaClass.SataSsd;
        bool trimDisabledOnSsd = isSsd && !trimEffectivelyEnabled;

        if (trimDisabledOnSsd)
        {
            return BuildItem(
                knobKey: "Storage_Trim",
                category: "Storage I/O",
                knobName: "SSD/NVMe TRIM & NTFS 8.3 Policy",
                detectedState: detected,
                osDefault: osDefault,
                recommendation: "TRIM/UNMAP is explicitly disabled on an SSD/NVMe system. Re-enabling TRIM (0) allows Windows to notify the SSD controller of unallocated blocks to aid garbage collection and sustained write performance (actual impact depends on controller, over-provisioning, and workload).",
                verdict: ArchitectureAlignmentVerdict.ConflictsWithArchitecture,
                evidenceBasis: ArchitectureEvidenceBasis.ConfirmedFact,
                applicability: applicability,
                tradeOffs: tradeOffs,
                registryState: trimDisabled.State);
        }

        string rec = isSsd
            ? "TRIM/UNMAP is active, allowing the OS to inform the SSD controller of unallocated blocks to aid garbage collection and sustained write performance (impact varies by controller, over-provisioning, and workload). NTFS 8.3 can be left at OS default or disabled (1) if no legacy 8.3 path tooling is needed."
            : "Primary storage is non-SSD (TRIM is not applicable to traditional HDDs). NTFS 8.3 policy is workload-dependent.";

        return BuildItem(
            knobKey: "Storage_Trim",
            category: "Storage I/O",
            knobName: "SSD/NVMe TRIM & NTFS 8.3 Policy",
            detectedState: detected,
            osDefault: osDefault,
            recommendation: rec,
            verdict: ArchitectureAlignmentVerdict.Aligned,
            evidenceBasis: ArchitectureEvidenceBasis.ConfirmedFact,
            applicability: applicability,
            tradeOffs: tradeOffs,
            registryState: trimDisabled.State);
    }

    private static ArchitectureAlignmentItem BuildUnreadableRegistryItem(
        string knobKey,
        string category,
        string knobName,
        RegistryReadResult<int> reg,
        string osDefault,
        string applicability,
        string tradeOffs)
    {
        string detected = reg.State switch
        {
            RegistryReadState.AccessDenied => $"Access denied (unreadable registry value){(string.IsNullOrWhiteSpace(reg.ErrorMessage) ? "" : $": {reg.ErrorMessage}")}",
            RegistryReadState.InvalidType => $"Invalid registry value type ({reg.RawKind?.ToString() ?? "Unknown"}) — expected REG_DWORD",
            _ => $"Registry read error{(string.IsNullOrWhiteSpace(reg.ErrorMessage) ? "" : $": {reg.ErrorMessage}")}"
        };

        return BuildItem(
            knobKey: knobKey,
            category: category,
            knobName: knobName,
            detectedState: detected,
            osDefault: osDefault,
            recommendation: "Informational / Inconclusive: State could not be verified reliably; no recommendation emitted until access/type issue is resolved.",
            verdict: ArchitectureAlignmentVerdict.InformationalInconclusive,
            evidenceBasis: ArchitectureEvidenceBasis.InformationalInconclusive,
            applicability: applicability,
            tradeOffs: tradeOffs,
            registryState: reg.State,
            probeStatus: reg.State == RegistryReadState.AccessDenied
                ? SystemProbeStatus.ElevationRequired
                : SystemProbeStatus.Unavailable);
    }

    private static ArchitectureAlignmentItem BuildItem(
        string knobKey,
        string category,
        string knobName,
        string detectedState,
        string osDefault,
        string recommendation,
        ArchitectureAlignmentVerdict verdict,
        ArchitectureEvidenceBasis evidenceBasis,
        string applicability,
        string tradeOffs,
        RegistryReadState? registryState = null,
        SystemProbeStatus probeStatus = SystemProbeStatus.Confirmed,
        bool isLocked = false,
        string actionHint = "")
    {
        string combinedExplanation = $"{recommendation} Applicability: {applicability} Trade-offs: {tradeOffs}";
        return new ArchitectureAlignmentItem
        {
            KnobKey = knobKey,
            Category = category,
            KnobName = knobName,
            DetectedState = detectedState,
            OsDefault = osDefault,
            Recommendation = recommendation,
            EvidenceBasis = evidenceBasis,
            EvidenceBasisLabel = FormatEvidenceBasisLabel(evidenceBasis),
            ApplicabilityConditions = applicability,
            TradeOffs = tradeOffs,
            RegistryState = registryState,
            ProbeStatus = probeStatus,
            CurrentValue = detectedState,
            OptimalTarget = osDefault,
            Verdict = verdict,
            VerdictLabel = FormatVerdictLabel(verdict),
            Explanation = combinedExplanation,
            IsLocked = isLocked,
            ActionHint = actionHint
        };
    }

    public static string FormatVerdictLabel(ArchitectureAlignmentVerdict verdict)
    {
        var loc = LocalizationService.Instance;
        return verdict switch
        {
            ArchitectureAlignmentVerdict.Aligned => loc["Arch.VerdictAligned"],
            ArchitectureAlignmentVerdict.RecommendedForAbTest => loc["Arch.VerdictAbTest"],
            ArchitectureAlignmentVerdict.LockedByPlatformDependency => loc["Arch.VerdictPlatformLocked"],
            ArchitectureAlignmentVerdict.ConflictsWithArchitecture => loc["Arch.VerdictConflict"],
            ArchitectureAlignmentVerdict.InformationalInconclusive => loc["Arch.VerdictInconclusive"],
            _ => loc["Arch.VerdictInconclusive"]
        };
    }

    public static string FormatEvidenceBasisLabel(ArchitectureEvidenceBasis basis)
    {
        var loc = LocalizationService.Instance;
        return basis switch
        {
            ArchitectureEvidenceBasis.ConfirmedFact => loc["Arch.EvidenceFact"],
            ArchitectureEvidenceBasis.PlatformConstraint => loc["Arch.EvidenceConstraint"],
            ArchitectureEvidenceBasis.BenchmarkObservation => loc["Arch.EvidenceBenchmark"],
            _ => loc["Arch.EvidenceInconclusive"]
        };
    }

    private static string FormatNetThrottle(int val) =>
        val == unchecked((int)0xFFFFFFFF) || val == -1 ? "Disabled (0xFFFFFFFF)" : $"{val}";
}

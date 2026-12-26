using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed record WizardSafeRecommendation(
    string Id,
    string DeviceName,
    string FriendlyExplanation,
    string CurrentVersion,
    string TargetVersion,
    string CategoryBadge,
    bool IsUpdateCandidate,
    bool IsSelectedByDefault = true);

public enum WizardPerformanceOptionKind
{
    SafeMsiMode,
    WindowsLatencyPreset,
    StandbyMemoryPurge,
    SafeDriverStoreCleanup,
    HardwareHealthAndBcdSummary
}

public sealed record WizardPerformanceOption(
    string Id,
    WizardPerformanceOptionKind Kind,
    string Title,
    string Description,
    string CurrentStateText,
    string ApplicabilityBadge,
    bool IsRecommended,
    bool IsEnabled,
    bool IsSelectedByDefault,
    bool RequiresElevation,
    bool RequiresReboot,
    string DisabledOrCautionReason = "",
    bool IsLinkOnly = false);

public sealed class WizardStateMachine
{
    public const int TotalSteps = 4;

    public int CurrentStep { get; private set; } = 1;
    public bool HasCompletedScan { get; private set; }
    public bool EnableWeeklyBackgroundCheck { get; set; } = true;
    public bool IncludePerformanceTweaks { get; set; } = false;
    public IReadOnlyList<WizardSafeRecommendation> SafeRecommendations { get; private set; } = Array.Empty<WizardSafeRecommendation>();
    public IReadOnlyList<WizardPerformanceOption> PerformanceOptions { get; private set; } = Array.Empty<WizardPerformanceOption>();

    public bool CanGoBack => CurrentStep > 1;
    public bool CanGoNext => CurrentStep < TotalSteps;
    public bool IsFinalStep => CurrentStep == TotalSteps;

    public string StepTitle => CurrentStep switch
    {
        1 => "Adım 1/4 — Bilgisayarını Tanıyalım",
        2 => "Adım 2/4 — Tek Tıkla Akıllı Tarama",
        3 => "Adım 3/4 — Güvenli Öneriler (Basit Mod)",
        4 => "Adım 4/4 — Yedekle, Uygula ve Otomatik Kontrol",
        _ => "Hızlı Bakım Sihirbazı"
    };

    public void Next()
    {
        if (CurrentStep < TotalSteps)
            CurrentStep++;
    }

    public void Back()
    {
        if (CurrentStep > 1)
            CurrentStep--;
    }

    public void GoToStep(int step)
    {
        CurrentStep = Math.Clamp(step, 1, TotalSteps);
    }

    public void Reset()
    {
        CurrentStep = 1;
        HasCompletedScan = false;
        IncludePerformanceTweaks = false;
        SafeRecommendations = Array.Empty<WizardSafeRecommendation>();
        PerformanceOptions = Array.Empty<WizardPerformanceOption>();
    }

    /// <summary>
    /// Returns performance options ONLY when the user explicitly opted into IncludePerformanceTweaks.
    /// When opted out (default), returns an empty list so the wizard stays strictly driver-only.
    /// </summary>
    public IReadOnlyList<WizardPerformanceOption> GetVisiblePerformanceOptions() =>
        IncludePerformanceTweaks ? PerformanceOptions : Array.Empty<WizardPerformanceOption>();

    public void PopulateScanResults(
        IEnumerable<DriverUpdateResult> catalogResults,
        IEnumerable<MissingDeviceItem> missingDevices)
    {
        var recs = new List<WizardSafeRecommendation>();

        // Only surface 100% verified safe UpdateAvailable candidates (NEVER AltBranch, NEVER Incompatible)
        foreach (var r in catalogResults)
        {
            if (r.Status != DriverComparisonStatus.UpdateAvailable || r.BestCandidate == null)
                continue;

            recs.Add(new WizardSafeRecommendation(
                Id: r.Device.InstanceId,
                DeviceName: r.Device.DeviceName,
                FriendlyExplanation: BuildPlainExplanation(r.Device.DeviceClass, isMissing: false),
                CurrentVersion: string.IsNullOrWhiteSpace(r.Device.DriverVersion) ? "Yok" : r.Device.DriverVersion,
                TargetVersion: r.BestCandidate.Version,
                CategoryBadge: r.BestCandidate.OemBadge,
                IsUpdateCandidate: true,
                IsSelectedByDefault: true));
        }

        // Only surface genuinely actionable missing/problem devices (NEVER CpuVendorMismatch Intel-on-AMD traps!)
        foreach (var m in missingDevices)
        {
            if (m.Reason == MissingDeviceReason.CpuVendorMismatch || !m.IsSearchableInCatalog)
                continue;
            if (m.Reason == MissingDeviceReason.GenericSwComponent)
                continue; // keep beginner mode ultra-clean and free of technical SWC noise

            recs.Add(new WizardSafeRecommendation(
                Id: m.InstanceId,
                DeviceName: m.DeviceName,
                FriendlyExplanation: BuildPlainExplanation(m.DeviceClass, isMissing: true),
                CurrentVersion: "Eksik / Sorunlu",
                TargetVersion: "Katalogdan Ara",
                CategoryBadge: m.ReasonLabel,
                IsUpdateCandidate: false,
                IsSelectedByDefault: false));
        }

        SafeRecommendations = recs;
        HasCompletedScan = true;
    }

    /// <summary>
    /// Dynamically evaluates safe, evidence-based performance &amp; cleanup options tailored to
    /// DynamicSystemProfile and current hardware/memory/DriverStore/BCD state.
    /// Strictly locks USB xHCI, gates battery-sensitive tweaks, disables Standby purge on HDD,
    /// and never exposes /force DriverStore deletion.
    /// </summary>
    public void PopulatePerformanceOptions(
        DynamicSystemProfile profile,
        IReadOnlyList<MsiDeviceEntry> msiDevices,
        IReadOnlyList<InputLagSetting> inputLagSettings,
        MemoryStatusSnapshot memoryStatus,
        DriverCleanupScanReport cleanupReport,
        BcdAuditReport bcdAudit,
        IReadOnlyList<DiskHealthInfo> disks)
    {
        var loc = LocalizationService.Instance;
        bool isBattery = profile.PowerSource is SystemPowerSource.Battery or SystemPowerSource.BatterySaver;
        var list = new List<WizardPerformanceOption>();

        // 1. Safe PCIe MSI Mode (strictly SafeRecommended GPU & NIC only; USB xHCI always locked!)
        var safeMsiEligible = msiDevices
            .Where(d => d.RiskLevel == MsiRiskLevel.SafeRecommended && !d.MsiSupported)
            .ToList();
        int safeMsiTotal = msiDevices.Count(d => d.RiskLevel == MsiRiskLevel.SafeRecommended);
        int lockedUsbCount = msiDevices.Count(d => d.RiskLevel == MsiRiskLevel.HighRiskLocked);

        string msiState = safeMsiEligible.Count > 0
            ? $"{safeMsiEligible.Count}/{safeMsiTotal} GPU/NIC ready · {lockedUsbCount} USB xHCI locked"
            : safeMsiTotal > 0
                ? $"{safeMsiTotal}/{safeMsiTotal} GPU/NIC already enabled · {lockedUsbCount} USB xHCI locked"
                : $"0 eligible GPU/NIC · {lockedUsbCount} USB xHCI locked";

        list.Add(new WizardPerformanceOption(
            Id: "perf.msi_safe",
            Kind: WizardPerformanceOptionKind.SafeMsiMode,
            Title: loc["Wizard.PerfMsiTitle"],
            Description: loc["Wizard.PerfMsiDesc"],
            CurrentStateText: msiState,
            ApplicabilityBadge: safeMsiEligible.Count > 0 ? loc["Wizard.PerfBadgeRecommended"] : loc["Wizard.PerfBadgeReady"],
            IsRecommended: safeMsiEligible.Count > 0,
            IsEnabled: safeMsiEligible.Count > 0,
            IsSelectedByDefault: safeMsiEligible.Count > 0,
            RequiresElevation: true,
            RequiresReboot: true));

        // 2. Evidence-based Windows & Latency Profile (MMCSS / Game Mode / NTFS 8.3 — battery-aware!)
        string[] safeLatencyKeys =
        {
            "MMCSS_SystemResponsiveness",
            "MMCSS_Games_GpuPriority",
            "MMCSS_Games_Priority",
            "MMCSS_Games_SchedulingCategory",
            "MMCSS_Games_SfioPriority",
            "Windows_GameMode"
        };
        var latencySubset = inputLagSettings
            .Where(s => safeLatencyKeys.Contains(s.Key, StringComparer.OrdinalIgnoreCase))
            .ToList();
        int nonOptimalLatency = latencySubset.Count(s => s.CanToggle && !s.IsOptimal);
        bool latencyApplicable = nonOptimalLatency > 0 || latencySubset.Count == 0;

        string latencyState = isBattery
            ? $"{profile.ProfileBadge} · {nonOptimalLatency} safe item(s) · AC-only USB/power tweaks excluded"
            : $"{profile.ProfileBadge} · {nonOptimalLatency} adjustable MMCSS/Game Mode item(s)";
        string latencyBadge = isBattery
            ? loc["Wizard.PerfBadgeBatteryLimited"]
            : (nonOptimalLatency > 0 ? loc["Wizard.PerfBadgeRecommended"] : loc["Wizard.PerfBadgeReady"]);
        string latencyCaution = isBattery
            ? (profile.Recommendations.TryGetValue("Usb3_LpmAcOff", out var usbRec) ? usbRec.Reason : "")
            : "";

        list.Add(new WizardPerformanceOption(
            Id: "perf.windows_latency",
            Kind: WizardPerformanceOptionKind.WindowsLatencyPreset,
            Title: loc["Wizard.PerfLatencyTitle"],
            Description: loc["Wizard.PerfLatencyDesc"],
            CurrentStateText: latencyState,
            ApplicabilityBadge: latencyBadge,
            IsRecommended: !isBattery && nonOptimalLatency > 0,
            IsEnabled: latencyApplicable,
            IsSelectedByDefault: !isBattery && nonOptimalLatency > 0,
            RequiresElevation: true,
            RequiresReboot: false,
            DisabledOrCautionReason: latencyCaution));

        // 3. Smart Memory / Standby Cache Purge (recommended ONLY under RAM pressure on SSD/NVMe; disabled on HDD!)
        bool isHdd = profile.PrimaryStorageClass == StorageMediaClass.Hdd;
        bool memPressure = !isHdd && memoryStatus.ShouldRecommendPurge;
        string memState = memoryStatus.TotalMb > 0
            ? $"Free: {memoryStatus.FreeMb:F0} MB · Standby: {memoryStatus.StandbyMb:F0} MB ({memoryStatus.StandbyPercent:F1}%)"
            : memoryStatus.RecommendationText;
        string memBadge = isHdd
            ? loc["Wizard.PerfBadgeDisabled"]
            : memPressure
                ? loc["Wizard.PerfBadgeRecommended"]
                : loc["Wizard.PerfBadgeOptional"];
        string memCaution = isHdd
            ? (profile.Recommendations.TryGetValue("Memory_StandbyPurge", out var memRec) ? memRec.Reason : "HDD")
            : (!memPressure ? memoryStatus.RecommendationText : "");

        list.Add(new WizardPerformanceOption(
            Id: "perf.memory_standby",
            Kind: WizardPerformanceOptionKind.StandbyMemoryPurge,
            Title: loc["Wizard.PerfMemoryTitle"],
            Description: loc["Wizard.PerfMemoryDesc"],
            CurrentStateText: memState,
            ApplicabilityBadge: memBadge,
            IsRecommended: memPressure,
            IsEnabled: !isHdd,
            IsSelectedByDefault: memPressure,
            RequiresElevation: true,
            RequiresReboot: false,
            DisabledOrCautionReason: memCaution));

        // 4. Safe Superseded DriverStore (oem*.inf) & .cab Cache Cleanup (no /force; verified backup gate!)
        var removableSuperseded = cleanupReport.SupersededPackages
            .Where(p => !p.IsActiveOnDevice && !p.IsProtectedCritical)
            .ToList();
        long removableBytes = removableSuperseded.Sum(p => p.SizeBytes) + cleanupReport.KernCacheBytes;
        bool hasCleanable = removableSuperseded.Count > 0 || cleanupReport.KernCacheBytes > 0;
        string cleanupState = $"{removableSuperseded.Count} oem*.inf ({SupersededDriverPackage.FormatBytes(removableSuperseded.Sum(p => p.SizeBytes))}) · .cab cache: {cleanupReport.KernCacheSizeText}";

        list.Add(new WizardPerformanceOption(
            Id: "perf.driverstore_cleanup",
            Kind: WizardPerformanceOptionKind.SafeDriverStoreCleanup,
            Title: loc["Wizard.PerfCleanupTitle"],
            Description: loc["Wizard.PerfCleanupDesc"],
            CurrentStateText: cleanupState,
            ApplicabilityBadge: hasCleanable ? loc["Wizard.PerfBadgeOptional"] : loc["Wizard.PerfBadgeReady"],
            IsRecommended: removableBytes >= 512L * 1024 * 1024,
            IsEnabled: hasCleanable,
            IsSelectedByDefault: false,
            RequiresElevation: removableSuperseded.Count > 0,
            RequiresReboot: false));

        // 5. Hardware Health (S.M.A.R.T.) & BCD Quick Summary (Read-Only link card)
        string diskSummary = disks.Count > 0
            ? $"{disks.Count} disk(s) · {disks[0].FriendlyName} ({disks[0].HealthStatus})"
            : "S.M.A.R.T. pending";
        string bcdSummary = bcdAudit.Success
            ? (bcdAudit.IsHealthyNativeTsc ? "BCD: Native Invariant TSC" : $"BCD: {bcdAudit.Findings.Count} finding(s)")
            : (bcdAudit.RequiresElevation ? "BCD: UAC required" : "BCD: Unconfirmed");

        list.Add(new WizardPerformanceOption(
            Id: "perf.health_bcd_summary",
            Kind: WizardPerformanceOptionKind.HardwareHealthAndBcdSummary,
            Title: loc["Wizard.PerfHealthTitle"],
            Description: loc["Wizard.PerfHealthDesc"],
            CurrentStateText: $"{diskSummary} · {bcdSummary}",
            ApplicabilityBadge: disks.Any(d => d.IsWarning) || (bcdAudit.Success && !bcdAudit.IsHealthyNativeTsc)
                ? loc["Wizard.PerfBadgeRecommended"]
                : loc["Wizard.PerfBadgeReady"],
            IsRecommended: false,
            IsEnabled: true,
            IsSelectedByDefault: false,
            RequiresElevation: false,
            RequiresReboot: false,
            IsLinkOnly: true));

        PerformanceOptions = list;
    }

    public static string BuildPlainExplanation(string? deviceClass, bool isMissing)
    {
        string cls = (deviceClass ?? string.Empty).Trim();
        if (isMissing)
        {
            return "Bu donanımın sürücüsü eksik veya hata veriyor — sistem kararlılığı için kurulum önerilir.";
        }

        if (cls.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) || cls.Equals("Audio", StringComparison.OrdinalIgnoreCase))
            return "Ses sürücüsü güncel değil — daha temiz ses kalitesi ve kararlılık için önerilir.";
        if (cls.Equals("Net", StringComparison.OrdinalIgnoreCase) || cls.Equals("Networking", StringComparison.OrdinalIgnoreCase))
            return "Ağ (Wi-Fi / Ethernet) sürücüsü güncel değil — daha stabil bağlantı ve düşük ping için önerilir.";
        if (cls.Equals("Display", StringComparison.OrdinalIgnoreCase) || cls.Equals("Video", StringComparison.OrdinalIgnoreCase))
            return "Ekran kartı sürücüsü güncel değil — oyun performansı ve görüntü kararlılığı için önerilir.";
        if (cls.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
            return "Bluetooth sürücüsü güncel değil — kulaklık ve çevre birimi bağlantılarının kararlılığı için önerilir.";
        if (cls.Equals("HIDClass", StringComparison.OrdinalIgnoreCase) || cls.Equals("Mouse", StringComparison.OrdinalIgnoreCase))
            return "Dokunmatik yüzey / giriş aygıtı sürücüsü için doğrulanmış yeni sürüm mevcut.";

        return "Bu donanım için Microsoft tarafından imzalanmış daha güncel ve güvenli bir sürücü bulundu.";
    }
}

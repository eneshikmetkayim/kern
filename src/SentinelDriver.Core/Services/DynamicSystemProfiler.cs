using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// On-demand, read-only system and usage profiler (zero background polling).
/// Detects form factor, power source, GPU topology, storage class, and workstation workloads
/// to compute dynamic per-tweak safety and efficiency recommendations.
/// </summary>
public sealed class DynamicSystemProfiler
{
    private readonly IPowerPlanProvider _powerPlanProvider;

    public DynamicSystemProfiler(IPowerPlanProvider? powerPlanProvider = null)
    {
        _powerPlanProvider = powerPlanProvider ?? PowerPlanService.Default;
    }

    private static readonly HashSet<int> LaptopChassisTypes = new()
    {
        8, 9, 10, 11, 12, 14, 18, 21, 30, 31, 32
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag; // 1 = Battery Saver On
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    public static (bool OnBattery, bool BatterySaverActive, SystemPowerSource PowerSource) QueryPowerState()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                bool saver = status.SystemStatusFlag == 1;
                bool onBattery = status.ACLineStatus == 0;
                if (saver) return (true, true, SystemPowerSource.BatterySaver);
                if (onBattery) return (true, false, SystemPowerSource.Battery);
                if (status.ACLineStatus == 1) return (false, false, SystemPowerSource.AcPower);
            }
        }
        catch { }

        return (false, false, SystemPowerSource.Unknown);
    }

    public Task<DynamicSystemProfile> ProfileAsync(
        SystemHardwareInfo sysInfo,
        IReadOnlyList<DiskHealthInfo>? disks = null,
        string activePowerPlanName = "",
        int monitorHz = 60,
        int renderTier = 2,
        CancellationToken ct = default)
    {
        return Task.Run(() => ProfileInternal(sysInfo, disks, activePowerPlanName, monitorHz, renderTier, ct), ct);
    }

    private DynamicSystemProfile ProfileInternal(
        SystemHardwareInfo sysInfo,
        IReadOnlyList<DiskHealthInfo>? disks,
        string activePowerPlanName,
        int monitorHz,
        int renderTier,
        CancellationToken ct)
    {
        var (_, _, powerSource) = QueryPowerState();
        var activePlan = _powerPlanProvider.GetActivePowerPlan();
        string resolvedPlanName = !string.IsNullOrWhiteSpace(activePlan.FriendlyName)
            ? activePlan.FriendlyName
            : activePowerPlanName;

        var formFactor = DetectFormFactor();
        var (gpuTopology, hasAmd, hasNvidia, hasIntel) = DetectGpuTopology(sysInfo.Gpus);
        var primaryStorage = DetectPrimaryStorageClass(disks);
        bool hasWslOrDocker = DetectWslOrDocker();
        var mem = MemoryOptimizationService.ReadMemoryStatus(primaryStorage);

        return BuildProfile(
            formFactor: formFactor,
            powerSource: powerSource,
            activePowerPlanName: resolvedPlanName,
            cpuVendor: sysInfo.CpuVendor,
            cpuName: sysInfo.CpuName,
            gpuTopology: gpuTopology,
            hasAmdGpu: hasAmd,
            hasNvidiaGpu: hasNvidia,
            hasIntelGpu: hasIntel,
            totalRamGb: sysInfo.TotalRamGb > 0 ? sysInfo.TotalRamGb : Math.Round(mem.TotalMb / 1024.0, 1),
            availableRamGb: Math.Round((mem.FreeMb + mem.StandbyMb) / 1024.0, 1),
            primaryStorageClass: primaryStorage,
            hasWslOrDocker: hasWslOrDocker,
            monitorHz: monitorHz,
            renderTier: renderTier,
            activePowerPlanGuid: activePlan.GuidString,
            activePowerPlanKind: activePlan.Kind,
            activePowerPlanProbeStatus: activePlan.ProbeStatus);
    }

    /// <summary>
    /// Pure profile assembly + dynamic per-tweak recommendation evaluator (100% unit-testable).
    /// </summary>
    public static DynamicSystemProfile BuildProfile(
        SystemFormFactor formFactor,
        SystemPowerSource powerSource,
        string activePowerPlanName,
        string cpuVendor,
        string cpuName,
        GpuTopologyKind gpuTopology,
        bool hasAmdGpu,
        bool hasNvidiaGpu,
        bool hasIntelGpu,
        double totalRamGb,
        double availableRamGb,
        StorageMediaClass primaryStorageClass,
        bool hasWslOrDocker,
        int monitorHz,
        int renderTier,
        string activePowerPlanGuid = "",
        PowerPlanKind activePowerPlanKind = PowerPlanKind.Unknown,
        SystemProbeStatus? activePowerPlanProbeStatus = null)
    {
        bool isBattery = powerSource is SystemPowerSource.Battery or SystemPowerSource.BatterySaver;
        var recs = new Dictionary<string, TweakRecommendation>(StringComparer.OrdinalIgnoreCase);

        void SetRec(string key, TweakRecommendationLevel level, string reason) =>
            recs[key] = new TweakRecommendation { SettingKey = key, Level = level, Reason = reason };

        // MMCSS & Game Mode: universally safe and efficient on both AC and battery
        SetRec("MMCSS_SystemResponsiveness", TweakRecommendationLevel.Recommended,
            "Oyun ve etkileşimli uygulamalara arka plan servislerine karşı öncelik verir.");
        SetRec("MMCSS_Games_GpuPriority", TweakRecommendationLevel.Recommended,
            "DirectX GPU iş parçacığı önceliğini optimize eder.");
        SetRec("MMCSS_Games_Priority", TweakRecommendationLevel.Recommended,
            "Oyun iş parçacığı CPU zamanlama önceliğini optimize eder.");
        SetRec("MMCSS_Games_SchedulingCategory", TweakRecommendationLevel.Recommended,
            "Oyun görevleri için Yüksek (High) zamanlama sınıfı.");
        SetRec("MMCSS_Games_SfioPriority", TweakRecommendationLevel.Recommended,
            "Oyun G/Ç (I/O) akış önceliğini optimize eder.");
        SetRec("Windows_GameMode", TweakRecommendationLevel.Recommended,
            "Oyun sırasında arka plan güncellemelerini ve bildirim kesintilerini susturur.");

        // HAGS
        if (hasNvidiaGpu || hasAmdGpu)
        {
            SetRec("Windows_HAGS", TweakRecommendationLevel.Recommended,
                "Harici/modern GPU iş zamanlaması ve DLSS Frame Generation için önerilir (yeniden başlatma gerekir).");
        }
        else
        {
            SetRec("Windows_HAGS", TweakRecommendationLevel.Neutral,
                "Tümleşik grafikte etkisi iş yüküne göre değişebilir.");
        }

        // Win32PrioritySeparation
        SetRec("Win32PrioritySeparation", TweakRecommendationLevel.Recommended,
            "Ön plan pencere yanıtlılığını dengeler (0x26 önerilen dengeli profil).");

        // NTFS 8.3 & SSD TRIM
        if (primaryStorageClass is StorageMediaClass.NVMe or StorageMediaClass.SataSsd)
        {
            SetRec("Ntfs_Disable8dot3", TweakRecommendationLevel.Neutral,
                "Eski DOS 8.3 kısa ad üretimini kapatmak çok dosyalı dizinlerde meta veri yükünü azaltabilir; 16-bit/8.3 bağımlı eski araçlar varsa açık bırakılmalıdır.");
            SetRec("Ssd_TrimEnabled", TweakRecommendationLevel.Recommended,
                "TRIM/UNMAP, boşaltılan blokları SSD denetleyicisine bildirerek çöp toplama (garbage collection) ve sürekli yazma kararlılığına yardımcı olur; gerçek etki denetleyici, aşırı tahsis ve iş yüküne bağlıdır.");
        }
        else if (primaryStorageClass == StorageMediaClass.Unknown)
        {
            SetRec("Ntfs_Disable8dot3", TweakRecommendationLevel.Neutral,
                "Birincil disk sınıfı doğrulanamadı; varsayılan ayar korunabilir.");
            SetRec("Ssd_TrimEnabled", TweakRecommendationLevel.Neutral,
                "Birincil disk sınıfı (SSD/HDD) doğrulanamadı; disk türü doğrulandıktan sonra değerlendirilmelidir.");
        }
        else
        {
            SetRec("Ntfs_Disable8dot3", TweakRecommendationLevel.Neutral,
                "Çok sayıda dosya barındıran klasörlerde dizin aramasını hafifletir.");
            SetRec("Ssd_TrimEnabled", TweakRecommendationLevel.NotApplicableForHardware,
                "Birincil disk HDD görünüyor; TRIM yalnızca SSD/NVMe sürücüler içindir.");
        }

        // USB 3 LPM & Power Plan tweaks — strictly gated on Battery!
        if (isBattery)
        {
            SetRec("Usb3_LpmAcOff", TweakRecommendationLevel.NotRecommendedOnBattery,
                "Pil/Pil Tasarrufu modunda USB güç tasarrufunu kapatmak pil ömrünü kısaltır — 'Önerilenleri Uygula' dışında bırakıldı.");
            SetRec("PowerPlan_HighPerf", TweakRecommendationLevel.NotRecommendedOnBattery,
                "Pil kullanımında Dengeli (Balanced) güç planı AMD CPPC / Modern Standby verimliliği için önerilir.");
        }
        else
        {
            SetRec("Usb3_LpmAcOff", TweakRecommendationLevel.Recommended,
                "Prizde (AC) çalışırken USB 3.0 uyanma gecikmelerini azaltır.");
            SetRec("PowerPlan_HighPerf",
                cpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase) && formFactor == SystemFormFactor.Laptop
                    ? TweakRecommendationLevel.Neutral
                    : TweakRecommendationLevel.Recommended,
                cpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase)
                    ? "AMD Ryzen dizüstü sistemlerde Dengeli (Balanced) plan CPPC çekirdek park/boost verimliliği için genellikle en iyisidir."
                    : "Prizde düşük gecikme için Yüksek Performans veya Dengeli plan seçilebilir.");
        }

        // AMD ULPS — strictly gated to AMD GPU hardware AND AC power!
        if (!hasAmdGpu)
        {
            SetRec("Amd_EnableUlps", TweakRecommendationLevel.NotApplicableForHardware,
                "Sistemde AMD Radeon GPU bulunamadı; bu ayar uygulanmaz.");
        }
        else if (isBattery)
        {
            SetRec("Amd_EnableUlps", TweakRecommendationLevel.NotRecommendedOnBattery,
                "Pil modunda AMD ULPS uyku durumunu kapatmak boşta güç tüketimini artırır.");
        }
        else
        {
            SetRec("Amd_EnableUlps", TweakRecommendationLevel.Neutral,
                "Hibrit AMD grafiklerde uyanma takılması yaşanıyorsa kapatılabilir; normalde varsayılan bırakılır.");
        }

        // Standby Cache Purge — NOT recommended on HDD-only systems!
        if (primaryStorageClass == StorageMediaClass.Hdd)
        {
            SetRec("Memory_StandbyPurge", TweakRecommendationLevel.Warning,
                "HDD sistemlerde Standby önbelleğini temizlemek uygulamaların diskten yavaş yeniden yüklenmesine yol açar; önerilmez.");
        }
        else
        {
            SetRec("Memory_StandbyPurge", TweakRecommendationLevel.Neutral,
                "Yalnızca boş RAM < 1 GB ve Standby > %30 olduğunda SSD/NVMe sistemlerde önerilir.");
        }

        string formText = formFactor switch
        {
            SystemFormFactor.Laptop => "Laptop",
            SystemFormFactor.Desktop => "Masaüstü",
            _ => "Windows PC"
        };
        string powerText = powerSource switch
        {
            SystemPowerSource.AcPower => "Prizde (AC)",
            SystemPowerSource.Battery => "Pilde",
            SystemPowerSource.BatterySaver => "Pil Tasarrufu",
            _ => "Güç Bilinmiyor"
        };
        string storageText = primaryStorageClass switch
        {
            StorageMediaClass.NVMe => "NVMe SSD",
            StorageMediaClass.SataSsd => "SATA SSD",
            StorageMediaClass.Hdd => "HDD",
            _ => "Depolama"
        };
        string gpuText = gpuTopology switch
        {
            GpuTopologyKind.Hybrid => "Hibrit GPU",
            GpuTopologyKind.Discrete => "Harici GPU",
            GpuTopologyKind.Integrated => "Tümleşik GPU",
            _ => "GPU"
        };

        string badge = $"{formText} · {powerText}";
        string workloadSuffix = hasWslOrDocker ? " · WSL/Docker" : "";
        string summary = $"{formText} · {powerText} · {storageText} · {gpuText} · {totalRamGb:F0} GB RAM · {Math.Clamp(monitorHz, 60, 240)} Hz{workloadSuffix}";

        var resolvedKind = activePowerPlanKind != PowerPlanKind.Unknown
            ? activePowerPlanKind
            : PowerPlanService.ClassifySchemeGuid(activePowerPlanGuid);
        var resolvedProbeStatus = activePowerPlanProbeStatus
            ?? (!string.IsNullOrWhiteSpace(activePowerPlanGuid) || !string.IsNullOrWhiteSpace(activePowerPlanName)
                ? SystemProbeStatus.Confirmed
                : SystemProbeStatus.Unavailable);

        return new DynamicSystemProfile
        {
            FormFactor = formFactor,
            PowerSource = powerSource,
            ActivePowerPlanName = activePowerPlanName,
            ActivePowerPlanGuid = activePowerPlanGuid,
            ActivePowerPlanKind = resolvedKind,
            ActivePowerPlanProbeStatus = resolvedProbeStatus,
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuTopology = gpuTopology,
            HasAmdGpu = hasAmdGpu,
            HasNvidiaGpu = hasNvidiaGpu,
            HasIntelGpu = hasIntelGpu,
            TotalRamGb = totalRamGb,
            AvailableRamGb = availableRamGb,
            PrimaryStorageClass = primaryStorageClass,
            HasWslOrDocker = hasWslOrDocker,
            MonitorHz = Math.Clamp(monitorHz <= 0 ? 60 : monitorHz, 60, 240),
            RenderTier = Math.Clamp(renderTier, 0, 2),
            ProfileBadge = badge,
            ContextSummary = summary,
            Recommendations = recs
        };
    }

    public static (GpuTopologyKind Topology, bool HasAmd, bool HasNvidia, bool HasIntel) DetectGpuTopology(IReadOnlyList<string> gpus)
    {
        bool hasAmd = false, hasNvidia = false, hasIntel = false;
        bool hasDiscrete = false, hasIntegrated = false;

        foreach (var g in gpus)
        {
            if (string.IsNullOrWhiteSpace(g)) continue;
            if (g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                hasNvidia = true;
                hasDiscrete = true;
            }
            if (g.Contains("AMD", StringComparison.OrdinalIgnoreCase) || g.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            {
                hasAmd = true;
                if (g.Contains("RX ", StringComparison.OrdinalIgnoreCase) || g.Contains("XT", StringComparison.OrdinalIgnoreCase))
                    hasDiscrete = true;
                else
                    hasIntegrated = true;
            }
            if (g.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            {
                hasIntel = true;
                if (g.Contains("Arc A", StringComparison.OrdinalIgnoreCase) || g.Contains("Arc B", StringComparison.OrdinalIgnoreCase))
                    hasDiscrete = true;
                else
                    hasIntegrated = true;
            }
        }

        var topo = (hasDiscrete && hasIntegrated)
            ? GpuTopologyKind.Hybrid
            : hasDiscrete
                ? GpuTopologyKind.Discrete
                : hasIntegrated
                    ? GpuTopologyKind.Integrated
                    : GpuTopologyKind.Unknown;

        return (topo, hasAmd, hasNvidia, hasIntel);
    }

    private static SystemFormFactor DetectFormFactor()
    {
        try
        {
            using (var s = new ManagementObjectSearcher("SELECT ChassisTypes FROM Win32_SystemEnclosure"))
            using (var col = s.Get())
            {
                foreach (ManagementBaseObject item in col)
                {
                    using (item)
                    {
                        if (item["ChassisTypes"] is ushort[] types && types.Any(t => LaptopChassisTypes.Contains(t)))
                            return SystemFormFactor.Laptop;
                        if (item["ChassisTypes"] is int[] itypes && itypes.Any(t => LaptopChassisTypes.Contains(t)))
                            return SystemFormFactor.Laptop;
                    }
                }
            }

            using (var bs = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_Battery"))
            using (var bcol = bs.Get())
            {
                if (bcol.Count > 0) return SystemFormFactor.Laptop;
            }

            return SystemFormFactor.Desktop;
        }
        catch
        {
            return SystemFormFactor.Unknown;
        }
    }

    private static StorageMediaClass DetectPrimaryStorageClass(IReadOnlyList<DiskHealthInfo>? disks)
    {
        if (disks != null && disks.Count > 0)
        {
            if (disks.Any(d => d.MediaClass == StorageMediaClass.NVMe)) return StorageMediaClass.NVMe;
            if (disks.Any(d => d.MediaClass == StorageMediaClass.SataSsd)) return StorageMediaClass.SataSsd;
            if (disks.Any(d => d.MediaClass == StorageMediaClass.Hdd)) return StorageMediaClass.Hdd;
        }

        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            using var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT MediaType, BusType FROM MSFT_PhysicalDisk"));
            using var col = s.Get();
            bool hasSsd = false, hasHdd = false;
            foreach (ManagementBaseObject item in col)
            {
                using (item)
                {
                    int bus = Convert.ToInt32(item["BusType"] ?? 0);
                    int media = Convert.ToInt32(item["MediaType"] ?? 0);
                    if (bus == 15) continue; // Virtual disk
                    if (bus == 17) return StorageMediaClass.NVMe;
                    if (media == 4) hasSsd = true;
                    else if (media == 3) hasHdd = true;
                }
            }
            if (hasSsd) return StorageMediaClass.SataSsd;
            if (hasHdd) return StorageMediaClass.Hdd;
        }
        catch { }

        return StorageMediaClass.Unknown;
    }

    private static bool DetectWslOrDocker()
    {
        var reader = WindowsRegistryStateReader.Default;
        try
        {
            using var wsl = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss", writable: false);
            if (wsl != null && wsl.SubKeyCount > 0) return true;
        }
        catch { }

        var docker = reader.SubKeyExists(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\com.docker.service");
        return docker.IsPresent;
    }
}

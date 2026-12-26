using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class InputLagTuningService
{
    private const string MmcssPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string MmcssGamesPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
    private const string GameBarPath = @"Software\Microsoft\GameBar";
    private const string GraphicsDriversPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string PriorityControlPath = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
    private const string FileSystemPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string KernelSessionPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Kernel";

    // Standard Powercfg GUIDs for USB 3 Link Power Management
    private const string UsbSubgroupGuid = "2a737441-1930-4402-8d77-b2bebba308a3";
    private const string Usb3LpmGuid = "d4e98f31-5ffe-4ce1-be31-1b38b384c009";

    private readonly RegistryBackupService _backupService;
    private readonly IRegistryStateReader _registryReader;

    [DllImport("ntdll.dll", SetLastError = false)]
    private static extern int NtQueryTimerResolution(
        out uint minimumResolution,
        out uint maximumResolution,
        out uint currentResolution);

    public InputLagTuningService(
        RegistryBackupService? backupService = null,
        IRegistryStateReader? registryReader = null)
    {
        _backupService = backupService ?? new RegistryBackupService();
        _registryReader = registryReader ?? WindowsRegistryStateReader.Default;
    }

    public static TimerResolutionInfo QueryTimerResolution()
    {
        try
        {
            int status = NtQueryTimerResolution(out uint min, out uint max, out uint cur);
            if (status == 0)
            {
                return new TimerResolutionInfo
                {
                    IsSuccess = true,
                    Min100Ns = min,
                    Max100Ns = max,
                    Current100Ns = cur,
                    MinMs = Math.Round(min / 10000.0, 4),
                    MaxMs = Math.Round(max / 10000.0, 4),
                    CurrentMs = Math.Round(cur / 10000.0, 4)
                };
            }
        }
        catch { }

        return new TimerResolutionInfo { IsSuccess = false };
    }

    public Task<InputLagSnapshot> InspectAllAsync(CancellationToken ct = default)
        => Task.Run(() => InspectAllInternal(ct), ct);

    private InputLagSnapshot InspectAllInternal(CancellationToken ct)
    {
        var timer = QueryTimerResolution();
        var settings = ReadRegistrySettings(_registryReader);
        var netAdapters = InspectNetworkAdapters(ct);
        var (powerPlans, powerStatus, activeGuid, usb3LpmAc) = InspectPowerPlans();

        return new InputLagSnapshot
        {
            TimerResolution = timer,
            Settings = settings,
            NetworkAdapters = netAdapters,
            PowerPlans = powerPlans,
            PowerPlansProbeStatus = powerStatus,
            ActivePowerPlanGuid = activeGuid,
            ActiveUsb3LpmAc = usb3LpmAc,
            CapturedAt = DateTimeOffset.Now
        };
    }

    public static IReadOnlyList<InputLagSetting> ReadRegistrySettings(IRegistryStateReader? reader = null)
    {
        var r = reader ?? WindowsRegistryStateReader.Default;
        var list = new List<InputLagSetting>();

        static string FormatUnreadable<T>(RegistryReadResult<T> res) => res.State switch
        {
            RegistryReadState.AccessDenied => "Access Denied",
            RegistryReadState.InvalidType => $"Invalid Type ({res.RawKind?.ToString() ?? "Unknown"})",
            _ => "Read Error"
        };

        // 1. MMCSS SystemResponsiveness (10 vs OS default 20)
        var sysResp = r.ReadDword(RegistryHive.LocalMachine, MmcssPath, "SystemResponsiveness");
        list.Add(new InputLagSetting
        {
            Key = "MMCSS_SystemResponsiveness",
            DisplayName = "MMCSS SystemResponsiveness",
            Category = "MMCSS & Oyun Zamanlayıcısı",
            Description = "Arka plan servislerine ayrılan CPU rezervasyonunu ayarlar (varsayılan %20; %10 etkileşimli/oyun yüklerinde A/B testi ile değerlendirilebilir).",
            CurrentValue = sysResp.IsUnreadable ? FormatUnreadable(sysResp) : (sysResp.IsMissing ? "20 (OS Default)" : $"{sysResp.Value}"),
            RecommendedValue = "10 (A/B)",
            IsOptimal = sysResp.IsPresent && sysResp.Value <= 10,
            CanToggle = sysResp.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = MmcssPath,
            ValueName = "SystemResponsiveness",
            RegistryState = sysResp.State,
            ReadErrorDetail = sysResp.ErrorMessage
        });

        // 2. MMCSS Games GPU Priority (8)
        var gpuPrio = r.ReadDword(RegistryHive.LocalMachine, MmcssGamesPath, "GPU Priority");
        list.Add(new InputLagSetting
        {
            Key = "MMCSS_Games_GpuPriority",
            DisplayName = "MMCSS Games — GPU Priority",
            Category = "MMCSS & Oyun Zamanlayıcısı",
            Description = "Oyun iş parçacıkları için DirectX GPU önceliği (önerilen: 8).",
            CurrentValue = gpuPrio.IsUnreadable ? FormatUnreadable(gpuPrio) : (gpuPrio.IsMissing ? "8 (OS Default)" : $"{gpuPrio.Value}"),
            RecommendedValue = "8",
            IsOptimal = gpuPrio.IsConfirmed && (gpuPrio.IsMissing || gpuPrio.Value == 8),
            CanToggle = gpuPrio.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = MmcssGamesPath,
            ValueName = "GPU Priority",
            RegistryState = gpuPrio.State,
            ReadErrorDetail = gpuPrio.ErrorMessage
        });

        // 3. MMCSS Games Priority (6)
        var gamesPrio = r.ReadDword(RegistryHive.LocalMachine, MmcssGamesPath, "Priority");
        list.Add(new InputLagSetting
        {
            Key = "MMCSS_Games_Priority",
            DisplayName = "MMCSS Games — CPU Priority",
            Category = "MMCSS & Oyun Zamanlayıcısı",
            Description = "Oyun görevi için zamanlayıcı önceliği (varsayılan: 2; 6 değeri A/B testi ile değerlendirilebilir).",
            CurrentValue = gamesPrio.IsUnreadable ? FormatUnreadable(gamesPrio) : (gamesPrio.IsMissing ? "2 (OS Default)" : $"{gamesPrio.Value}"),
            RecommendedValue = "6",
            IsOptimal = gamesPrio.IsPresent && gamesPrio.Value == 6,
            CanToggle = gamesPrio.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = MmcssGamesPath,
            ValueName = "Priority",
            RegistryState = gamesPrio.State,
            ReadErrorDetail = gamesPrio.ErrorMessage
        });

        // 4. MMCSS Games Scheduling Category (High)
        var schedCat = r.ReadString(RegistryHive.LocalMachine, MmcssGamesPath, "Scheduling Category");
        list.Add(new InputLagSetting
        {
            Key = "MMCSS_Games_SchedulingCategory",
            DisplayName = "MMCSS Games — Scheduling Category",
            Category = "MMCSS & Oyun Zamanlayıcısı",
            Description = "Oyunların CPU zamanlama sınıfı (varsayılan: Medium; High iş yüküne göre değerlendirilebilir).",
            CurrentValue = schedCat.IsUnreadable ? FormatUnreadable(schedCat) : (schedCat.IsMissing ? "Medium (OS Default)" : schedCat.Value!),
            RecommendedValue = "High",
            IsOptimal = schedCat.IsPresent && string.Equals(schedCat.Value, "High", StringComparison.OrdinalIgnoreCase),
            CanToggle = schedCat.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = MmcssGamesPath,
            ValueName = "Scheduling Category",
            RegistryState = schedCat.State,
            ReadErrorDetail = schedCat.ErrorMessage
        });

        // 5. MMCSS Games SFIO Priority (High)
        var sfio = r.ReadString(RegistryHive.LocalMachine, MmcssGamesPath, "SFIO Priority");
        list.Add(new InputLagSetting
        {
            Key = "MMCSS_Games_SfioPriority",
            DisplayName = "MMCSS Games — SFIO Priority",
            Category = "MMCSS & Oyun Zamanlayıcısı",
            Description = "Oyun I/O akışı önceliği (varsayılan: Normal; High iş yüküne göre değerlendirilebilir).",
            CurrentValue = sfio.IsUnreadable ? FormatUnreadable(sfio) : (sfio.IsMissing ? "Normal (OS Default)" : sfio.Value!),
            RecommendedValue = "High",
            IsOptimal = sfio.IsPresent && string.Equals(sfio.Value, "High", StringComparison.OrdinalIgnoreCase),
            CanToggle = sfio.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = MmcssGamesPath,
            ValueName = "SFIO Priority",
            RegistryState = sfio.State,
            ReadErrorDetail = sfio.ErrorMessage
        });

        // 6. Windows Game Mode (HKCU AutoGameModeEnabled)
        var gameMode = r.ReadDword(RegistryHive.CurrentUser, GameBarPath, "AutoGameModeEnabled");
        list.Add(new InputLagSetting
        {
            Key = "Windows_GameMode",
            DisplayName = "Windows Oyun Modu (Game Mode)",
            Category = "Grafik & Görüntü",
            Description = "Arka plan Windows Update sürücü yüklemelerini ve bildirim kesintilerini oyun sırasında durdurur.",
            CurrentValue = gameMode.IsUnreadable
                ? FormatUnreadable(gameMode)
                : gameMode.IsMissing
                    ? "1 (OS Default)"
                    : (gameMode.Value == 1 ? "Açık (1)" : $"Kapalı ({gameMode.Value})"),
            RecommendedValue = "Açık (1)",
            IsOptimal = gameMode.IsConfirmed && (gameMode.IsMissing || gameMode.Value == 1),
            CanToggle = gameMode.IsConfirmed,
            RegistryHive = "HKCU",
            RegistryPath = GameBarPath,
            ValueName = "AutoGameModeEnabled",
            RegistryState = gameMode.State,
            ReadErrorDetail = gameMode.ErrorMessage
        });

        // 7. Hardware-Accelerated GPU Scheduling (HwSchMode = 2)
        var hags = r.ReadDword(RegistryHive.LocalMachine, GraphicsDriversPath, "HwSchMode");
        list.Add(new InputLagSetting
        {
            Key = "Windows_HAGS",
            DisplayName = "Donanım Hızlandırmalı GPU Zamanlaması (HAGS)",
            Category = "Grafik & Görüntü",
            Description = "GPU bellek/iş zamanlamasını GPU'ya devreder; etki GPU/sürücü/iş yüküne göre değişir (RTX 40 DLSS Frame Generation için gereklidir; yeniden başlatma gerekir).",
            CurrentValue = hags.IsUnreadable
                ? FormatUnreadable(hags)
                : hags.IsMissing
                    ? "OS/Driver Default (Missing)"
                    : (hags.Value == 2 ? "Açık (2)" : $"Kapalı ({hags.Value})"),
            RecommendedValue = "İş yüküne göre (A/B)",
            IsOptimal = hags.IsPresent && hags.Value == 2,
            CanToggle = hags.IsConfirmed,
            WarningText = "Değişiklik yeniden başlatma gerektirir.",
            RegistryHive = "HKLM",
            RegistryPath = GraphicsDriversPath,
            ValueName = "HwSchMode",
            RegistryState = hags.State,
            ReadErrorDetail = hags.ErrorMessage
        });

        // 8. Win32PrioritySeparation (0x02 Default, 0x26 Balanced Foreground, 0x28 Short Fixed)
        var win32Prio = r.ReadDword(RegistryHive.LocalMachine, PriorityControlPath, "Win32PrioritySeparation");
        list.Add(new InputLagSetting
        {
            Key = "Win32PrioritySeparation",
            DisplayName = "Win32PrioritySeparation (Ön Plan Zamanlayıcı)",
            Category = "Windows Zamanlama & Depolama",
            Description = "Ön plan pencere CPU zaman dilimini ayarlar (0x02 Windows Varsayılanı · 0x26 / 0x28 iş yüküne bağlı A/B seçenekleri).",
            CurrentValue = win32Prio.IsUnreadable
                ? FormatUnreadable(win32Prio)
                : win32Prio.IsMissing
                    ? "0x02 (OS Default)"
                    : FormatPrioritySeparation(win32Prio.Value),
            RecommendedValue = "0x02 / 0x26 (A/B)",
            IsOptimal = win32Prio.IsPresent && win32Prio.Value is 0x26 or 0x28,
            CanToggle = win32Prio.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = PriorityControlPath,
            ValueName = "Win32PrioritySeparation",
            RegistryState = win32Prio.State,
            ReadErrorDetail = win32Prio.ErrorMessage
        });

        // 9. NTFS 8.3 Short Name Creation (1 = Disabled on all volumes)
        var disable8dot3 = r.ReadDword(RegistryHive.LocalMachine, FileSystemPath, "NtfsDisable8dot3NameCreation");
        list.Add(new InputLagSetting
        {
            Key = "Ntfs_Disable8dot3",
            DisplayName = "NTFS 8.3 Kısa Dosya Adı Oluşturma",
            Category = "Windows Zamanlama & Depolama",
            Description = "Eski MS-DOS 8.3 kısa ad üretimini kapatarak çok dosyalı dizinlerde meta veri yükünü azaltabilir; 8.3 kullanan eski yazılımlar varsa varsayılan bırakılmalıdır.",
            CurrentValue = disable8dot3.IsUnreadable
                ? FormatUnreadable(disable8dot3)
                : disable8dot3.IsMissing
                    ? "2 (OS Default — Per-Volume)"
                    : (disable8dot3.Value == 1 ? "Kapalı (1)" : $"Açık/Birim Bazlı ({disable8dot3.Value})"),
            RecommendedValue = "İş yüküne göre (1 veya 2)",
            IsOptimal = disable8dot3.IsPresent && disable8dot3.Value == 1,
            CanToggle = disable8dot3.IsConfirmed,
            RegistryHive = "HKLM",
            RegistryPath = FileSystemPath,
            ValueName = "NtfsDisable8dot3NameCreation",
            RegistryState = disable8dot3.State,
            ReadErrorDetail = disable8dot3.ErrorMessage
        });

        // 10. SSD TRIM Status (NtfsDisableDeleteNotify: 0 or Missing = TRIM Enabled)
        var trimDisabled = r.ReadDword(RegistryHive.LocalMachine, FileSystemPath, "NtfsDisableDeleteNotify");
        bool trimEnabled = trimDisabled.IsMissing || (trimDisabled.IsPresent && trimDisabled.Value == 0);
        list.Add(new InputLagSetting
        {
            Key = "Ssd_TrimEnabled",
            DisplayName = "SSD / NVMe TRIM Durumu (DisableDeleteNotify)",
            Category = "Windows Zamanlama & Depolama",
            Description = "TRIM/UNMAP, boşaltılan blokları SSD denetleyicisine bildirerek çöp toplama ve sürekli yazma kararlılığına yardımcı olur; gerçek etki denetleyici, aşırı tahsis ve iş yüküne bağlıdır.",
            CurrentValue = trimDisabled.IsUnreadable
                ? FormatUnreadable(trimDisabled)
                : trimDisabled.IsMissing
                    ? "Etkin (OS Default)"
                    : (trimDisabled.Value == 0 ? "Etkin (0)" : $"Devre Dışı ({trimDisabled.Value})"),
            RecommendedValue = "Etkin (0)",
            IsOptimal = trimDisabled.IsConfirmed && trimEnabled,
            CanToggle = trimDisabled.IsPresent && trimDisabled.Value != 0,
            RegistryHive = "HKLM",
            RegistryPath = FileSystemPath,
            ValueName = "NtfsDisableDeleteNotify",
            RegistryState = trimDisabled.State,
            ReadErrorDetail = trimDisabled.ErrorMessage
        });

        return list;
    }

    public static string FormatPrioritySeparation(int value) => value switch
    {
        0x02 => "0x02 (Windows Varsayılanı)",
        0x26 => "0x26 (Dengeli Ön Plan)",
        0x28 => "0x28 (Kısa Sabit Kuantum)",
        _ => $"0x{value:X2} ({value})"
    };

    public BackupSnapshot SetWin32PrioritySeparation(int value)
    {
        if (!AdminHelper.IsElevated())
            throw new UnauthorizedAccessException("Win32PrioritySeparation ayarı için Yönetici (UAC) yetkisi gereklidir.");

        var write = new RegistryBackupService.PendingRegistryWrite(
            "HKLM", PriorityControlPath, "Win32PrioritySeparation", value, RegistryValueKind.DWord);
        return _backupService.ApplyWithAtomicBackup($"Win32PrioritySeparation -> {FormatPrioritySeparation(value)}", new[] { write });
    }

    public static RegistryReadResult<int> ReadGlobalTimerResolutionRequestsState(IRegistryStateReader? reader = null)
        => (reader ?? WindowsRegistryStateReader.Default).ReadDword(RegistryHive.LocalMachine, KernelSessionPath, "GlobalTimerResolutionRequests");

    public static int ReadGlobalTimerResolutionRequests()
    {
        var state = ReadGlobalTimerResolutionRequestsState();
        return state.IsPresent ? state.Value : 0;
    }

    public BackupSnapshot SetGlobalTimerResolutionRequests(bool enableGlobal)
    {
        if (!AdminHelper.IsElevated())
            throw new UnauthorizedAccessException("GlobalTimerResolutionRequests ayarı için Yönetici (UAC) yetkisi gereklidir.");

        int val = enableGlobal ? 1 : 0;
        var write = new RegistryBackupService.PendingRegistryWrite(
            "HKLM", KernelSessionPath, "GlobalTimerResolutionRequests", val, RegistryValueKind.DWord);
        return _backupService.ApplyWithAtomicBackup($"GlobalTimerResolutionRequests -> {val}", new[] { write });
    }

    public BackupSnapshot ApplySafeGamingPreset()
    {
        if (!AdminHelper.IsElevated())
            throw new UnauthorizedAccessException("Input Lag kayıt defteri ayarları için Yönetici (UAC) yetkisi gereklidir.");

        var writes = new List<RegistryBackupService.PendingRegistryWrite>
        {
            new("HKLM", MmcssPath, "SystemResponsiveness", 10, RegistryValueKind.DWord),
            new("HKLM", MmcssGamesPath, "GPU Priority", 8, RegistryValueKind.DWord),
            new("HKLM", MmcssGamesPath, "Priority", 6, RegistryValueKind.DWord),
            new("HKLM", MmcssGamesPath, "Scheduling Category", "High", RegistryValueKind.String),
            new("HKLM", MmcssGamesPath, "SFIO Priority", "High", RegistryValueKind.String),
            new("HKCU", GameBarPath, "AutoGameModeEnabled", 1, RegistryValueKind.DWord)
        };

        return _backupService.ApplyWithAtomicBackup("Input Lag Güvenli MMCSS & Oyun Modu Profili", writes);
    }

    public BackupSnapshot ToggleSetting(string settingKey, bool enableOptimal)
    {
        bool needsAdmin = !settingKey.Equals("Windows_GameMode", StringComparison.OrdinalIgnoreCase);
        if (needsAdmin && !AdminHelper.IsElevated())
            throw new UnauthorizedAccessException("Bu ayar için Yönetici (UAC) yetkisi gereklidir.");

        var write = settingKey switch
        {
            "MMCSS_SystemResponsiveness" => new RegistryBackupService.PendingRegistryWrite("HKLM", MmcssPath, "SystemResponsiveness", enableOptimal ? 10 : 20, RegistryValueKind.DWord),
            "MMCSS_Games_GpuPriority" => new RegistryBackupService.PendingRegistryWrite("HKLM", MmcssGamesPath, "GPU Priority", enableOptimal ? 8 : 2, RegistryValueKind.DWord),
            "MMCSS_Games_Priority" => new RegistryBackupService.PendingRegistryWrite("HKLM", MmcssGamesPath, "Priority", enableOptimal ? 6 : 2, RegistryValueKind.DWord),
            "MMCSS_Games_SchedulingCategory" => new RegistryBackupService.PendingRegistryWrite("HKLM", MmcssGamesPath, "Scheduling Category", enableOptimal ? "High" : "Medium", RegistryValueKind.String),
            "MMCSS_Games_SfioPriority" => new RegistryBackupService.PendingRegistryWrite("HKLM", MmcssGamesPath, "SFIO Priority", enableOptimal ? "High" : "Normal", RegistryValueKind.String),
            "Windows_GameMode" => new RegistryBackupService.PendingRegistryWrite("HKCU", GameBarPath, "AutoGameModeEnabled", enableOptimal ? 1 : 0, RegistryValueKind.DWord),
            "Windows_HAGS" => new RegistryBackupService.PendingRegistryWrite("HKLM", GraphicsDriversPath, "HwSchMode", enableOptimal ? 2 : 1, RegistryValueKind.DWord),
            "Win32PrioritySeparation" => new RegistryBackupService.PendingRegistryWrite("HKLM", PriorityControlPath, "Win32PrioritySeparation", enableOptimal ? 0x26 : 0x02, RegistryValueKind.DWord),
            "Ntfs_Disable8dot3" => new RegistryBackupService.PendingRegistryWrite("HKLM", FileSystemPath, "NtfsDisable8dot3NameCreation", enableOptimal ? 1 : 2, RegistryValueKind.DWord),
            "Ssd_TrimEnabled" => new RegistryBackupService.PendingRegistryWrite("HKLM", FileSystemPath, "NtfsDisableDeleteNotify", 0, RegistryValueKind.DWord),
            _ => throw new ArgumentException($"Bilinmeyen ayar anahtarı: {settingKey}")
        };

        return _backupService.ApplyWithAtomicBackup($"Input Lag Ayarı: {settingKey} -> {(enableOptimal ? "Optimal" : "Varsayılan")}", new[] { write });
    }

    public async Task<(bool Success, string Output)> ToggleNtRtf64BindingAsync(string adapterName, bool enable, CancellationToken ct = default)
    {
        if (!AdminHelper.IsElevated())
            return (false, "Ağ bağdaştırıcı filtresi değiştirmek için Yönetici (UAC) yetkisi gereklidir.");

        string cmd = enable
            ? $"Enable-NetAdapterBinding -Name '{adapterName.Replace("'", "''")}' -ComponentID 'nt_rtf64'"
            : $"Disable-NetAdapterBinding -Name '{adapterName.Replace("'", "''")}' -ComponentID 'nt_rtf64'";
        return await RunProcessAsync("powershell.exe", $"-NoProfile -NonInteractive -Command \"{cmd}\"", ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Output)> SetActivePowerPlanAsync(string planGuid, CancellationToken ct = default)
    {
        return await RunProcessAsync("powercfg.exe", $"/setactive {planGuid}", ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Output)> SetAcUsb3LinkPowerManagementAsync(int modeValue, CancellationToken ct = default)
    {
        // 0 = Off, 1 = Moderate, 2 = Maximum (safe Power Plan setting; never touches per-device USB Enum D3!)
        if (!AdminHelper.IsElevated())
            return (false, "AC USB 3 Link Power Management ayarı için Yönetici (UAC) yetkisi gereklidir.");

        var r1 = await RunProcessAsync("powercfg.exe", $"/setacvalueindex SCHEME_CURRENT {UsbSubgroupGuid} {Usb3LpmGuid} {modeValue}", ct).ConfigureAwait(false);
        if (!r1.Success) return r1;
        return await RunProcessAsync("powercfg.exe", "/setactive SCHEME_CURRENT", ct).ConfigureAwait(false);
    }

    private static IReadOnlyList<NetworkAdapterLatencyInfo> InspectNetworkAdapters(CancellationToken ct)
    {
        var adapters = new List<NetworkAdapterLatencyInfo>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\StandardCimv2");
            scope.Connect();

            // 1. Read physical/visible adapters
            var rawAdapters = new List<(string Name, string Desc, string Status)>();
            using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, InterfaceDescription, State, HardwareInterface FROM MSFT_NetAdapter")))
            using (var col = s.Get())
            {
                foreach (ManagementBaseObject item in col)
                {
                    using (item)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (item is not ManagementObject obj) continue;
                        bool isHw = obj["HardwareInterface"] is bool b && b;
                        if (!isHw) continue;
                        string name = obj["Name"]?.ToString() ?? "";
                        string desc = obj["InterfaceDescription"]?.ToString() ?? "";
                        string status = (obj["State"]?.ToString() ?? "") switch
                        {
                            "2" => "Bağlı",
                            "1" => "Bağlı Değil",
                            _ => "Mevcut"
                        };
                        rawAdapters.Add((name, desc, status));
                    }
                }
            }

            // 2. nt_rtf64 bindings
            var bindings = new Dictionary<string, (bool Has, bool Enabled)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var s = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT Name, ComponentID, Enabled FROM MSFT_NetAdapterBindingSettingData WHERE ComponentID = 'nt_rtf64'"));
                using var col = s.Get();
                foreach (ManagementBaseObject item in col)
                {
                    using (item)
                    {
                        if (item is not ManagementObject obj) continue;
                        string name = obj["Name"]?.ToString() ?? "";
                        bool enabled = obj["Enabled"] is bool eb && eb;
                        bindings[name] = (true, enabled);
                    }
                }
            }
            catch { }

            // 3. RSC settings
            var rscMap = new Dictionary<string, (bool? V4, bool? V6)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var s = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT Name, IPv4Enabled, IPv6Enabled FROM MSFT_NetAdapterRscSettingData"));
                using var col = s.Get();
                foreach (ManagementBaseObject item in col)
                {
                    using (item)
                    {
                        if (item is not ManagementObject obj) continue;
                        string name = obj["Name"]?.ToString() ?? "";
                        bool? v4 = obj["IPv4Enabled"] as bool?;
                        bool? v6 = obj["IPv6Enabled"] as bool?;
                        rscMap[name] = (v4, v6);
                    }
                }
            }
            catch { }

            // 4. Advanced properties (Flow Control, Interrupt Moderation)
            var advMap = new Dictionary<string, (string Flow, string IntrMod)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var s = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT Name, RegistryKeyword, DisplayValue FROM MSFT_NetAdapterAdvancedPropertySettingData WHERE RegistryKeyword = '*FlowControl' OR RegistryKeyword = '*InterruptModeration'"));
                using var col = s.Get();
                foreach (ManagementBaseObject item in col)
                {
                    using (item)
                    {
                        if (item is not ManagementObject obj) continue;
                        string name = obj["Name"]?.ToString() ?? "";
                        string kw = obj["RegistryKeyword"]?.ToString() ?? "";
                        string val = obj["DisplayValue"]?.ToString() ?? "Bilinmiyor";
                        advMap.TryGetValue(name, out var cur);
                        if (kw.Equals("*FlowControl", StringComparison.OrdinalIgnoreCase))
                            cur = (val, cur.IntrMod ?? "Bilinmiyor");
                        else
                            cur = (cur.Flow ?? "Bilinmiyor", val);
                        advMap[name] = cur;
                    }
                }
            }
            catch { }

            foreach (var a in rawAdapters)
            {
                bindings.TryGetValue(a.Name, out var bnd);
                rscMap.TryGetValue(a.Name, out var rsc);
                advMap.TryGetValue(a.Name, out var adv);

                adapters.Add(new NetworkAdapterLatencyInfo
                {
                    Name = a.Name,
                    InterfaceDescription = a.Desc,
                    Status = a.Status,
                    HasNtRtf64Binding = bnd.Has,
                    NtRtf64Enabled = bnd.Enabled,
                    RscIPv4Enabled = rsc.V4,
                    RscIPv6Enabled = rsc.V6,
                    FlowControl = string.IsNullOrWhiteSpace(adv.Flow) ? "Desteklenmiyor/Bilinmiyor" : adv.Flow,
                    InterruptModeration = string.IsNullOrWhiteSpace(adv.IntrMod) ? "Desteklenmiyor/Bilinmiyor" : adv.IntrMod
                });
            }
        }
        catch { }

        return adapters;
    }

    private static (IReadOnlyList<PowerPlanInfo> Plans, SystemProbeStatus Status, string ActiveGuid, string Usb3LpmAc) InspectPowerPlans()
    {
        var plans = new List<PowerPlanInfo>();
        string activeGuid = string.Empty;
        string usb3LpmAc = "Unavailable";
        var status = SystemProbeStatus.Unavailable;

        try
        {
            // Culture-independent primary path: Win32 powrprof.dll (PowerGetActiveScheme + PowerEnumerate + PowerReadFriendlyName)
            var active = PowerPlanService.Default.GetActivePowerPlan();
            if (active.IsConfirmed)
                activeGuid = active.GuidString;

            var enumerated = PowerPlanService.Default.EnumeratePowerPlans();
            if (enumerated.Count > 0)
            {
                plans.AddRange(enumerated);
                status = SystemProbeStatus.Confirmed;
            }
            else if (active.IsConfirmed)
            {
                plans.Add(new PowerPlanInfo
                {
                    Guid = active.GuidString,
                    Name = string.IsNullOrWhiteSpace(active.FriendlyName)
                        ? PowerPlanService.FormatKindLabel(active.Kind)
                        : active.FriendlyName,
                    IsActive = true
                });
                status = SystemProbeStatus.Confirmed;
            }

            var usbOut = RunProcessSync("powercfg.exe", $"/query SCHEME_CURRENT {UsbSubgroupGuid} {Usb3LpmGuid}");
            var acMatch = Regex.Match(usbOut, @"0x0000000([0-2])");
            if (acMatch.Success)
            {
                usb3LpmAc = acMatch.Groups[1].Value switch
                {
                    "0" => "Kapalı (0 - En Düşük Gecikme)",
                    "1" => "Orta Güç Tasarrufu (1)",
                    "2" => "Maksimum Güç Tasarrufu (2)",
                    _ => "Unavailable"
                };
            }
        }
        catch
        {
            status = SystemProbeStatus.Unavailable;
        }

        return (plans, status, activeGuid, usb3LpmAc);
    }

    private static string RunProcessSync(string exe, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi);
        if (p == null) return "";
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return output;
    }

    private static async Task<(bool Success, string Output)> RunProcessAsync(string exe, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi);
        if (p == null) return (false, $"{exe} başlatılamadı.");
        var stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var stderr = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode == 0, $"{stdout}\n{stderr}".Trim());
    }
}

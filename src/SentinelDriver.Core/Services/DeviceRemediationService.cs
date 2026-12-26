using System.Diagnostics;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed record DeviceRemediationResult(
    bool Success,
    bool RebootRequired,
    string ActionName,
    string BackupSnapshotPath,
    string OutputMessage,
    string ErrorMessage);

public sealed class DeviceRemediationService
{
    /// <summary>
    /// Critical Windows device classes that MUST NEVER be automatically disabled or removed
    /// to prevent unbootable OS, BSOD, lost keyboard/mouse input, or lost storage/display/network.
    /// </summary>
    private static readonly HashSet<string> CriticalDeviceClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "DiskDrive", "SCSIAdapter", "HDC", "StorageControllers", "Volume", "VolumeSnapshot",
        "System", "Processor", "Computer", "Firmware", "SecurityDevices",
        "Keyboard", "Mouse", "HIDClass", "USB", "USBDevice", "USBController",
        "Display", "Monitor", "Net", "Battery", "SmartCardReader", "Biometric"
    };

    private static readonly HashSet<uint> RestartableProblemCodes = new()
    {
        10, // CM_PROB_FAILED_START
        14, // CM_PROB_NEED_RESTART
        18, // CM_PROB_REINSTALL
        19, // CM_PROB_REGISTRY
        31, // CM_PROB_FAILED_ADD
        43  // CM_PROB_FAILED_POST_START
    };

    public static bool IsCriticalClass(string? deviceClass, string? instanceId = null)
    {
        if (!string.IsNullOrWhiteSpace(deviceClass) && CriticalDeviceClasses.Contains(deviceClass.Trim()))
            return true;

        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            string id = instanceId.Trim();
            if (id.StartsWith("STORAGE\\", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("ROOT\\VOLMGR", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("ACPI\\PNP0303", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("ACPI\\PNP0F", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsRestartableProblemCode(uint problemCode) => RestartableProblemCodes.Contains(problemCode);

    public static bool CanSafelyBackupAndDisable(
        MissingDeviceCategory category,
        string? deviceClass,
        string? instanceId,
        uint problemCode)
    {
        if (IsCriticalClass(deviceClass, instanceId))
            return false;

        return category switch
        {
            MissingDeviceCategory.CpuVendorMismatch => true,
            MissingDeviceCategory.OrphanedSwComponent => true,
            MissingDeviceCategory.ProblemDevice => problemCode is 39 or 52,
            _ => false
        };
    }

    public static string BuildRemediationGuidance(
        MissingDeviceCategory category,
        uint problemCode,
        string? deviceName,
        string? parentDeviceName)
    {
        string parentSuffix = !string.IsNullOrWhiteSpace(parentDeviceName)
            ? $" Üst donanım: {parentDeviceName}."
            : string.Empty;

        if (category == MissingDeviceCategory.CpuVendorMismatch)
        {
            return $"Bu yazılım bileşeni ({deviceName}) genellikle Intel ve AMD modelleri için ortak hazırlanan OEM sürücü paketinden (INF AddComponent) gelir; AMD işlemcide aktif çalışmaz ve boş c_swcomponent.inf üzerinde güvenle durur.{parentSuffix} Intel sürücüsü zorla kurulmamalıdır — zararsızsa Yoksay/Gizle veya isterseniz yedekleyip devre dışı bırakabilirsiniz.";
        }

        if (category == MissingDeviceCategory.ByDesignEmptySwComponent)
        {
            return $"Windows 11 DCH sürücü mimarisinde üreticiler yardımcı uygulama (Microsoft Store HSA) kancaları için tasarım gereği boş c_swcomponent.inf bileşenleri oluşturur (Hata Kodu 0, sıfır bellek/servis tüketimi).{parentSuffix} Gerçek bir donanım arızası değildir; isterseniz Katalogda Kontrol Et ile bileşen paketi olup olmadığına bakabilir veya Yoksay/Gizle ile listeden kaldırabilirsiniz.";
        }

        if (category == MissingDeviceCategory.MissingComponentInCatalog)
        {
            return $"Bu yazılım bileşeni şu an boş c_swcomponent.inf kullanıyor ancak Microsoft Update Catalog üzerinde eşleşen resmi bir bileşen paketi bulundu.{parentSuffix} İsteğe bağlı olarak Katalogdan İndir ve Kur seçeneğini kullanabilirsiniz.";
        }

        if (category == MissingDeviceCategory.OrphanedSwComponent)
        {
            return $"Bu yazılım bileşeni hata kodu ({problemCode}) bildiriyor veya üst donanımı olmadan yetim kalmış.{parentSuffix} Önce Katalogda Ara deneyebilir, gerekmezse yedekleyip devre dışı bırakabilir veya Yoksayabilirsiniz.";
        }

        return problemCode switch
        {
            28 => $"Aygıt için sürücü kurulu değil (Kod 28).{parentSuffix} Microsoft Update Catalog üzerinde HWID ile arayıp doğrulanmış WHCP paketini kuyruğa ekleyin veya OEM/Yonga Seti sayfasını kontrol edin.",
            10 => $"Aygıt başlatılamadı (Kod 10).{parentSuffix} Önce Cihazı Yeniden Başlat (pnputil /restart-device) deneyin; sorun sürerse mevcut sürücüyü yedekleyip Katalogdan güncel sürücüyü yeniden kurun.",
            31 => $"Bağımlı sürücü yüklenemedi (Kod 31).{parentSuffix} Önce Cihazı Yeniden Başlat deneyin veya Katalogdan üst/bağımlı sürücüyü yeniden kurun.",
            43 => $"Donanım/sürücü çalışma zamanı hatası bildirdi (Kod 43).{parentSuffix} Cihazı Yeniden Başlat ile sürücü yığınını tazeleyin; tekrarlarsa Katalogdan güncel WHQL/WHCP sürücü kurun.",
            39 or 52 => $"Sürücü yüklenemedi veya HVCI/dijital imza doğrulamasından geçemedi (Kod {problemCode}).{parentSuffix} Katalogdan WHQL/WHCP imzalı güncel sürüm arayın; kritik olmayan bir yardımcı aygıtsa yedekleyip devre dışı bırakabilirsiniz.",
            22 => $"Aygıt kullanıcı veya sistem tarafından devre dışı bırakılmış (Kod 22).{parentSuffix} Kullanmak istiyorsanız Aygıt Yöneticisinden etkinleştirin; kasıtlıysa Yoksayabilirsiniz.",
            14 => $"Değişikliklerin etkinleşmesi için Windows yeniden başlatması gerekiyor (Kod 14).{parentSuffix}",
            _ => $"Aygıt durumunu inceleyin ve gerekirse Microsoft Update Catalog üzerinden eşleşen sürücüyü arayın.{parentSuffix}"
        };
    }

    public async Task<DeviceRemediationResult> RestartDeviceAsync(
        string instanceId,
        LiveConsoleLogger? console = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            return new DeviceRemediationResult(false, false, "RestartDevice", "", "", "Geçersiz aygıt kimliği (InstanceId).");

        if (!AdminHelper.IsElevated())
            return new DeviceRemediationResult(false, false, "RestartDevice", "", "", "Aygıtı yeniden başlatmak için yönetici (UAC) yetkisi gereklidir.");

        console?.Log(ConsoleLogLevel.Info, "REMEDIATION", $"Aygıt yeniden başlatılıyor: pnputil /restart-device \"{instanceId}\"");
        var (exitCode, output) = await RunPnputilAsync($"/restart-device \"{instanceId}\"", ct).ConfigureAwait(false);
        bool reboot = exitCode == 3010;
        bool ok = exitCode == 0 || reboot;

        if (ok)
            console?.Log(ConsoleLogLevel.Success, "REMEDIATION", $"Aygıt yeniden başlatıldı (Exit={exitCode}): {instanceId}");
        else
            console?.Log(ConsoleLogLevel.Error, "REMEDIATION", $"Aygıt yeniden başlatılamadı (Exit={exitCode}): {output}");

        return new DeviceRemediationResult(
            ok,
            reboot,
            "RestartDevice",
            "",
            output,
            ok ? "" : $"pnputil /restart-device başarısız (Kod {exitCode}): {output}");
    }

    public async Task<DeviceRemediationResult> BackupAndDisableDeviceAsync(
        MissingDeviceItem device,
        DriverBackupService backupService,
        SystemHardwareInfo? sysInfo = null,
        LiveConsoleLogger? console = null,
        CancellationToken ct = default)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.InstanceId))
            return new DeviceRemediationResult(false, false, "DisableDevice", "", "", "Geçersiz aygıt.");

        if (IsCriticalClass(device.DeviceClass, device.InstanceId))
        {
            string blocked = $"Güvenlik kilidi: '{device.DeviceClass}' kritik sistem sınıfıdır; devre dışı bırakma/kaldırma engellendi.";
            console?.Log(ConsoleLogLevel.Warning, "REMEDIATION", blocked);
            return new DeviceRemediationResult(false, false, "DisableDevice", "", "", blocked);
        }

        if (!AdminHelper.IsElevated())
            return new DeviceRemediationResult(false, false, "DisableDevice", "", "", "Aygıtı devre dışı bırakmak için yönetici (UAC) yetkisi gereklidir.");

        string backupDir = string.Empty;

        // Auto-backup OEM INF package before modifying device state if it uses a third-party oem*.inf
        if (!string.IsNullOrWhiteSpace(device.InfName) &&
            device.InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
        {
            console?.Log(ConsoleLogLevel.Backup, "REMEDIATION", $"Ön güvenlik yedeği alınıyor: {device.InfName} ({device.DeviceName})");
            var targetPkg = new ThirdPartyDriverInfo
            {
                PublishedInfName = Path.GetFileName(device.InfName),
                OriginalInfName = Path.GetFileName(device.InfName),
                DeviceName = device.DeviceName,
                DeviceClass = device.DeviceClass,
                ProviderName = device.DriverProvider,
                DriverVersion = device.DriverVersion,
                DriverDate = device.DriverDate,
                InstanceIds = new[] { device.InstanceId }
            };

            var backup = await backupService.CreateBackupSnapshotAsync(
                new[] { targetPkg },
                "pre-remediation",
                sysInfo ?? new SystemHardwareInfo(),
                SentinelPaths.DriverBackupsDir,
                isAutoBackup: true,
                createSystemRestorePoint: false,
                logCallback: console != null ? (lvl, tag, msg) => console.Log(lvl, tag, msg) : null,
                ct: ct).ConfigureAwait(false);

            if (backup.Success)
                backupDir = backup.Snapshot?.SnapshotDirectory ?? string.Empty;
        }
        else
        {
            console?.Log(ConsoleLogLevel.Info, "REMEDIATION", $"Aygıt yerleşik Windows INF ({device.InfName}) kullanıyor; ek OEM paketi yedeği gerekmiyor.");
        }

        console?.Log(ConsoleLogLevel.Info, "REMEDIATION", $"Aygıt devre dışı bırakılıyor: pnputil /disable-device \"{device.InstanceId}\"");
        var (exitCode, output) = await RunPnputilAsync($"/disable-device \"{device.InstanceId}\"", ct).ConfigureAwait(false);
        bool reboot = exitCode == 3010;
        bool ok = exitCode == 0 || reboot;

        if (ok)
            console?.Log(ConsoleLogLevel.Success, "REMEDIATION", $"Aygıt güvenle devre dışı bırakıldı (Exit={exitCode}): {device.DeviceName}");
        else
            console?.Log(ConsoleLogLevel.Error, "REMEDIATION", $"Devre dışı bırakma başarısız (Exit={exitCode}): {output}");

        return new DeviceRemediationResult(
            ok,
            reboot,
            "DisableDevice",
            backupDir,
            output,
            ok ? "" : $"pnputil /disable-device başarısız (Kod {exitCode}): {output}");
    }

    private static async Task<(int ExitCode, string Output)> RunPnputilAsync(string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pnputil.exe",
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc == null)
            return (-1, "pnputil.exe başlatılamadı.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        string combined = ((await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false))).Trim();
        return (proc.ExitCode, combined);
    }
}

using System.Text.RegularExpressions;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class MsiModeService
{
    private static readonly Regex VenRegex = new(@"VEN_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DevRegex = new(@"DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SubsysRegex = new(@"SUBSYS_([0-9A-F]{8})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CcRegex = new(@"CC_([0-9A-F]{4,6})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly RegistryBackupService _backupService;

    public MsiModeService(RegistryBackupService? backupService = null)
    {
        _backupService = backupService ?? new RegistryBackupService();
    }

    public Task<IReadOnlyList<MsiDeviceEntry>> EnumeratePciDevicesAsync(CancellationToken ct = default)
        => Task.Run(() => EnumeratePciDevices(ct), ct);

    public IReadOnlyList<MsiDeviceEntry> EnumeratePciDevices(CancellationToken ct = default)
    {
        var results = new List<MsiDeviceEntry>();

        try
        {
            using var pciRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
            if (pciRoot == null) return results;

            foreach (var hwKeyName in pciRoot.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                using var hwKey = pciRoot.OpenSubKey(hwKeyName);
                if (hwKey == null) continue;

                foreach (var instName in hwKey.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    using var instKey = hwKey.OpenSubKey(instName);
                    if (instKey == null) continue;

                    string instanceId = $@"PCI\{hwKeyName}\{instName}";
                    string regBasePath = $@"SYSTEM\CurrentControlSet\Enum\{instanceId}";

                    // Filter to currently present devices via NativeCfgMgr32
                    var nativeInfo = NativeCfgMgr32.QueryDevNode(instanceId);
                    if (!nativeInfo.Located)
                        continue;

                    string rawName = instKey.GetValue("FriendlyName")?.ToString()
                                     ?? instKey.GetValue("DeviceDesc")?.ToString()
                                     ?? hwKeyName;
                    string deviceName = CleanDeviceDesc(rawName);
                    string serviceName = instKey.GetValue("Service")?.ToString() ?? string.Empty;
                    string className = instKey.GetValue("Class")?.ToString() ?? string.Empty;
                    var hwIds = ReadMultiStr(instKey, "HardwareID");
                    var compatIds = ReadMultiStr(instKey, "CompatibleIDs");

                    string combinedIds = string.Join(" ", hwIds.Concat(compatIds).Append(hwKeyName));
                    string ven = MatchGroup(VenRegex, combinedIds);
                    string dev = MatchGroup(DevRegex, combinedIds);
                    string subsys = MatchGroup(SubsysRegex, combinedIds);
                    string cc = MatchGroup(CcRegex, combinedIds);

                    bool msiSupported = false;
                    uint? msgLimit = null;
                    var priority = MsiDevicePriority.Undefined;

                    using (var msiKey = instKey.OpenSubKey(@"Device Parameters\Interrupt Management\MessageSignaledInterruptProperties"))
                    {
                        if (msiKey != null)
                        {
                            if (msiKey.GetValue("MSISupported") is int ms)
                                msiSupported = ms != 0;
                            if (msiKey.GetValue("MessageNumberLimit") is int lim && lim >= 0)
                                msgLimit = (uint)lim;
                        }
                    }

                    using (var affKey = instKey.OpenSubKey(@"Device Parameters\Interrupt Management\Affinity Policy"))
                    {
                        if (affKey != null && affKey.GetValue("DevicePriority") is int prio)
                        {
                            priority = prio switch
                            {
                                1 => MsiDevicePriority.Low,
                                2 => MsiDevicePriority.Normal,
                                3 => MsiDevicePriority.High,
                                _ => MsiDevicePriority.Undefined
                            };
                        }
                    }

                    var (risk, category, reason) = ClassifyDeviceRisk(deviceName, hwKeyName, combinedIds, className, serviceName, ven, dev, cc);

                    // Skip low-level PCI host/root bridges and ACPI system buses that aren't meaningful MSI tuning targets
                    if (category == "Bridge/System" && !msiSupported)
                        continue;

                    results.Add(new MsiDeviceEntry
                    {
                        DeviceName = deviceName,
                        InstanceId = instanceId,
                        VendorId = ven,
                        DeviceId = dev,
                        SubsysId = subsys,
                        ClassCode = cc,
                        DeviceCategory = category,
                        RiskLevel = risk,
                        RiskReason = reason,
                        MsiSupported = msiSupported,
                        MessageNumberLimit = msgLimit,
                        DevicePriority = priority,
                        OriginalMsiSupported = msiSupported,
                        OriginalMessageNumberLimit = msgLimit,
                        OriginalDevicePriority = priority,
                        RegistryBasePath = regBasePath,
                        ServiceName = serviceName
                    });
                }
            }
        }
        catch { }

        return results
            .OrderBy(d => d.RiskLevel)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Hard Safety Guardrail classifier for PCIe MSI Mode tuning.
    /// Locks USB xHCI controllers (CC_0C0330), ASMedia DEV_43D5, AMD AM4 DEV_145C, and never allows kbdclass manipulation.
    /// </summary>
    public static (MsiRiskLevel Risk, string Category, string Reason) ClassifyDeviceRisk(
        string deviceName,
        string hwKeyName,
        string combinedHardwareIds,
        string className,
        string serviceName,
        string vendorId,
        string deviceId,
        string classCode)
    {
        // Hard block: never touch kbdclass or keyboard/input class filters
        if (serviceName.Equals("kbdclass", StringComparison.OrdinalIgnoreCase) ||
            combinedHardwareIds.Contains("kbdclass", StringComparison.OrdinalIgnoreCase))
        {
            return (MsiRiskLevel.HighRiskLocked, "Klavye / Girdi",
                "KİLİTLİ: kbdclass veya klavye sürücüsüne dokunulması sistem kilitlenmesine yol açabilir.");
        }

        // Hard lock: USB xHCI controllers (CC_0C0330), ASMedia DEV_43D5, AMD AM4 DEV_145C, and general USB controllers (CC_0C03)
        bool isXhci = classCode.StartsWith("0C0330", StringComparison.OrdinalIgnoreCase) ||
                      combinedHardwareIds.Contains("CC_0C0330", StringComparison.OrdinalIgnoreCase);
        bool isAsMedia43D5 = deviceId.Equals("43D5", StringComparison.OrdinalIgnoreCase) ||
                             combinedHardwareIds.Contains("DEV_43D5", StringComparison.OrdinalIgnoreCase);
        bool isAmd145C = deviceId.Equals("145C", StringComparison.OrdinalIgnoreCase) ||
                         combinedHardwareIds.Contains("DEV_145C", StringComparison.OrdinalIgnoreCase);
        bool isUsbController = classCode.StartsWith("0C03", StringComparison.OrdinalIgnoreCase) ||
                               serviceName.Equals("USBXHCI", StringComparison.OrdinalIgnoreCase) ||
                               deviceName.Contains("USB xHCI", StringComparison.OrdinalIgnoreCase) ||
                               deviceName.Contains("USB 3.", StringComparison.OrdinalIgnoreCase) && deviceName.Contains("Host Controller", StringComparison.OrdinalIgnoreCase);

        if (isXhci || isAsMedia43D5 || isAmd145C || isUsbController)
        {
            string specific = isAsMedia43D5 ? "ASMedia DEV_43D5"
                : isAmd145C ? "AMD AM4 USB DEV_145C"
                : "USB xHCI Denetleyicisi (CC_0C0330)";
            return (MsiRiskLevel.HighRiskLocked, "USB xHCI Denetleyici",
                $"YÜKSEK RİSK KİLİTLİ ({specific}): MSI değişikliği USB klavye/fare donmasına veya kopmasına neden olabilir.");
        }

        // Safe Recommended: Discrete GPU (NVIDIA VEN_10DE or discrete Display adapters)
        bool isDisplay = classCode.StartsWith("0300", StringComparison.OrdinalIgnoreCase) ||
                         classCode.StartsWith("0302", StringComparison.OrdinalIgnoreCase) ||
                         className.Equals("Display", StringComparison.OrdinalIgnoreCase);
        if (isDisplay)
        {
            bool isIntegratedGpu =
                deviceName.Contains("780M", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Contains("680M", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Contains("Intel(R) UHD", StringComparison.OrdinalIgnoreCase) ||
                deviceName.Contains("Intel(R) Iris", StringComparison.OrdinalIgnoreCase);

            if (isIntegratedGpu)
            {
                return (MsiRiskLevel.Caution, "Dahili GPU (iGPU)",
                    "DİKKAT: Dahili grafik birimi (iGPU). Genellikle varsayılan MSI ayarında bırakılması güvenlidir.");
            }

            return (MsiRiskLevel.SafeRecommended, "Harici GPU (dGPU)",
                "GÜVENLİ & ÖNERİLEN: Harici ekran kartlarında MSI Mode gecikmeyi azaltır ve kararlıdır.");
        }

        // Safe Recommended: PCIe Network adapters (Ethernet / Wi-Fi)
        if (classCode.StartsWith("0200", StringComparison.OrdinalIgnoreCase) ||
            classCode.StartsWith("0280", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Net", StringComparison.OrdinalIgnoreCase))
        {
            return (MsiRiskLevel.SafeRecommended, "Ağ Denetleyicisi (NIC)",
                "GÜVENLİ & ÖNERİLEN: PCIe ağ kartlarında MSI Mode kesme gecikmesini düşürür.");
        }

        // Safe Recommended: NVMe Storage controllers
        if (classCode.StartsWith("0108", StringComparison.OrdinalIgnoreCase) ||
            serviceName.Equals("stornvme", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
        {
            return (MsiRiskLevel.SafeRecommended, "NVMe Depolama",
                "GÜVENLİ & ÖNERİLEN: NVMe denetleyiciler MSI-X/MSI için tasarlanmıştır.");
        }

        // Caution: Audio controllers (HDAudBus / High Definition Audio)
        if (classCode.StartsWith("0403", StringComparison.OrdinalIgnoreCase) ||
            classCode.StartsWith("0401", StringComparison.OrdinalIgnoreCase) ||
            serviceName.Equals("HDAudBus", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("High Definition Audio", StringComparison.OrdinalIgnoreCase))
        {
            return (MsiRiskLevel.Caution, "Ses Denetleyicisi (HDAudBus)",
                "DİKKAT: Bazı ses denetleyicilerinde MSI açmak seste cızırtı/çatırtı yapabilir. Gerekirse geri alın.");
        }

        // System bridges / SMBus / PSP / Management Engine
        if (classCode.StartsWith("06", StringComparison.OrdinalIgnoreCase) ||
            classCode.StartsWith("0C05", StringComparison.OrdinalIgnoreCase) ||
            classCode.StartsWith("08", StringComparison.OrdinalIgnoreCase) ||
            classCode.StartsWith("10", StringComparison.OrdinalIgnoreCase))
        {
            return (MsiRiskLevel.Caution, "Bridge/System",
                "Sistem yonga seti / köprü aygıtı — varsayılan ayarların korunması önerilir.");
        }

        return (MsiRiskLevel.Caution, string.IsNullOrWhiteSpace(className) ? "PCIe Aygıt" : className,
            "DİKKAT: Değişiklik öncesi otomatik kayıt defteri yedeği alınır.");
    }

    public BackupSnapshot ApplyChanges(
        IReadOnlyList<MsiDeviceEntry> modifiedDevices,
        bool allowHighRiskUnlock = false)
    {
        if (!AdminHelper.IsElevated())
            throw new UnauthorizedAccessException("MSI Mode değişiklikleri için Yönetici (UAC) yetkisi gereklidir.");

        var writes = new List<RegistryBackupService.PendingRegistryWrite>();

        foreach (var dev in modifiedDevices)
        {
            // Never allow touching kbdclass under any circumstance
            if (dev.ServiceName.Equals("kbdclass", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Güvenlik engeli: kbdclass kayıtlarına müdahale yasaktır.");

            if (dev.RiskLevel == MsiRiskLevel.HighRiskLocked && !allowHighRiskUnlock)
                throw new InvalidOperationException($"Güvenlik engeli: '{dev.DeviceName}' yüksek riskli USB kilitlidir.");

            string msiPath = $@"{dev.RegistryBasePath}\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties";
            string affPath = $@"{dev.RegistryBasePath}\Device Parameters\Interrupt Management\Affinity Policy";

            if (dev.MsiSupported != dev.OriginalMsiSupported)
            {
                writes.Add(new RegistryBackupService.PendingRegistryWrite(
                    "HKLM", msiPath, "MSISupported", dev.MsiSupported ? 1 : 0, RegistryValueKind.DWord));
            }

            if (dev.DevicePriority != dev.OriginalDevicePriority)
            {
                if (dev.DevicePriority == MsiDevicePriority.Undefined)
                {
                    writes.Add(new RegistryBackupService.PendingRegistryWrite(
                        "HKLM", affPath, "DevicePriority", null, RegistryValueKind.DWord, DeleteInstead: true));
                }
                else
                {
                    writes.Add(new RegistryBackupService.PendingRegistryWrite(
                        "HKLM", affPath, "DevicePriority", (int)dev.DevicePriority, RegistryValueKind.DWord));
                }
            }
        }

        if (writes.Count == 0)
            throw new InvalidOperationException("Uygulanacak değişiklik bulunamadı.");

        string desc = $"MSI Mode Güncellemesi ({modifiedDevices.Count} aygıt)";
        return _backupService.ApplyWithAtomicBackup(desc, writes);
    }

    private static string CleanDeviceDesc(string raw)
    {
        int idx = raw.LastIndexOf(';');
        return idx >= 0 && idx + 1 < raw.Length ? raw[(idx + 1)..].Trim() : raw.Trim();
    }

    private static IReadOnlyList<string> ReadMultiStr(RegistryKey key, string name)
    {
        var v = key.GetValue(name);
        if (v is string[] arr) return arr;
        if (v is string s) return new[] { s };
        return Array.Empty<string>();
    }

    private static string MatchGroup(Regex rx, string text)
    {
        var m = rx.Match(text);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : string.Empty;
    }
}

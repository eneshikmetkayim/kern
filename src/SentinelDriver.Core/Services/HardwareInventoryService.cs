using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class HardwareInventoryService
{
    private static readonly Regex SubsysVendorRegex = new(@"SUBSYS_[0-9A-F]{4}([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> NotableHardwareClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Display", "Net", "Media", "Bluetooth", "Biometric", "Camera", "Image",
        "HIDClass", "Sensor", "USB", "System", "SecurityDevices", "MTD", "SCSIAdapter"
    };

    private static readonly string[] IntelOnlyComponentHints =
    {
        "OVWrapN", "Intel(R) AI Boost", "Intel NPU", "Intel(R) NPU", "Intel(R) GNA",
        "Intel(R) IPU", "Intel(R) VPU", "Intel(R) Dynamic Tuning", "INTC10", "INT34"
    };

    private static readonly string[] SafeInboxDeviceNamePatterns =
    {
        "PCI Express Root", "PCI standard", "PCI-to-PCI", "High precision event timer",
        "Programmable interrupt", "System timer", "System CMOS", "Direct memory access",
        "Numeric data processor", "Motherboard resources", "ACPI ", "Microsoft ACPI",
        "Composite Bus", "NDIS Virtual", "Remote Desktop", "UMBus", "Plug and Play",
        "Volume Manager", "Generic PnP Monitor", "HID-compliant", "USB Composite Device",
        "USB Root Hub", "Generic USB Hub", "USB Input Device", "Standard PS/2",
        "Microsoft Basic Render", "WAN Miniport", "Microsoft Kernel Debug",
        "System Speaker", "High Definition Audio Bus", "Charge Arbitration", "Trusted Platform",
        "Standard NVM Express Controller", "Standard SATA AHCI Controller"
    };

    public Task<SystemHardwareInfo> GetSystemHardwareInfoAsync(CancellationToken ct = default)
        => Task.Run(() => CollectSystemHardwareInfo(ct), ct);

    public Task<(IReadOnlyList<InstalledDriver> Drivers, IReadOnlyList<MissingDeviceItem> MissingDevices)>
        ScanDevicesAsync(SystemHardwareInfo? sysInfo = null, CancellationToken ct = default)
        => Task.Run(() => ScanDevicesInternal(sysInfo, ct), ct);

    private SystemHardwareInfo CollectSystemHardwareInfo(CancellationToken ct)
    {
        string osName = "Windows 11";
        string osVersion = Environment.OSVersion.Version.ToString();
        string osBuild = Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);
        string arch = Environment.Is64BitOperatingSystem ? "AMD64" : "x86";
        string displayVersion = "";

        try
        {
            using var cvKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            displayVersion = cvKey?.GetValue("DisplayVersion")?.ToString() ?? string.Empty;
        }
        catch { }

        string sysMfg = "", sysModel = "", sysFamily = "", sysSku = "";
        double ramGb = 0;
        string bbMfg = "", bbProd = "", bbVer = "";
        string biosVendor = "", biosVer = "", biosDate = "";
        string cpuName = "", cpuVendor = "Other";
        var gpus = new List<string>();

        // Parallel independent WMI probes for significantly faster local SMBIOS collection
        Parallel.Invoke(
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 6 },
            () => QueryWmiSingle("SELECT Caption, Version, BuildNumber, OSArchitecture FROM Win32_OperatingSystem", obj =>
            {
                osName = GetStr(obj, "Caption", osName);
                osVersion = GetStr(obj, "Version", osVersion);
                osBuild = GetStr(obj, "BuildNumber", osBuild);
                var rawArch = GetStr(obj, "OSArchitecture", arch);
                if (rawArch.Contains("ARM", StringComparison.OrdinalIgnoreCase)) arch = "ARM64";
                else if (rawArch.Contains("64", StringComparison.OrdinalIgnoreCase)) arch = "AMD64";
            }),
            () => QueryWmiSingle("SELECT Manufacturer, Model, SystemFamily, SystemSKUNumber, TotalPhysicalMemory FROM Win32_ComputerSystem", obj =>
            {
                sysMfg = GetStr(obj, "Manufacturer");
                sysModel = GetStr(obj, "Model");
                sysFamily = GetStr(obj, "SystemFamily");
                sysSku = GetStr(obj, "SystemSKUNumber");
                if (ulong.TryParse(obj["TotalPhysicalMemory"]?.ToString(), out ulong bytes))
                    ramGb = Math.Round(bytes / (1024.0 * 1024.0 * 1024.0), 1);
            }),
            () => QueryWmiSingle("SELECT Manufacturer, Product, Version FROM Win32_BaseBoard", obj =>
            {
                bbMfg = GetStr(obj, "Manufacturer");
                bbProd = GetStr(obj, "Product");
                bbVer = GetStr(obj, "Version");
            }),
            () => QueryWmiSingle("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS", obj =>
            {
                biosVendor = GetStr(obj, "Manufacturer");
                biosVer = GetStr(obj, "SMBIOSBIOSVersion");
                biosDate = ParseWmiDate(GetStr(obj, "ReleaseDate"))?.ToString("yyyy-MM-dd") ?? GetStr(obj, "ReleaseDate");
            }),
            () => QueryWmiSingle("SELECT Name, Manufacturer FROM Win32_Processor", obj =>
            {
                cpuName = GetStr(obj, "Name");
                var mfg = GetStr(obj, "Manufacturer");
                if (mfg.Contains("AMD", StringComparison.OrdinalIgnoreCase) || cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
                    cpuVendor = "AMD";
                else if (mfg.Contains("Intel", StringComparison.OrdinalIgnoreCase) || cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                    cpuVendor = "Intel";
            }),
            () =>
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
                    using var collection = searcher.Get();
                    foreach (ManagementBaseObject item in collection)
                    {
                        using (item)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (item is ManagementObject obj)
                            {
                                var name = GetStr(obj, "Name");
                                if (!string.IsNullOrWhiteSpace(name) && !gpus.Contains(name, StringComparer.OrdinalIgnoreCase))
                                    gpus.Add(name);
                            }
                        }
                    }
                }
                catch { }
            });

        return new SystemHardwareInfo
        {
            OsName = osName,
            OsVersion = osVersion,
            OsBuild = osBuild,
            OsDisplayVersion = displayVersion,
            Architecture = arch,
            SystemManufacturer = OemVendorService.NormalizeDisplayModel(sysMfg),
            SystemModel = OemVendorService.NormalizeDisplayModel(sysModel),
            SystemFamily = OemVendorService.NormalizeDisplayModel(sysFamily),
            SystemSku = sysSku,
            BaseBoardManufacturer = OemVendorService.NormalizeDisplayModel(bbMfg),
            BaseBoardProduct = OemVendorService.NormalizeDisplayModel(bbProd),
            BaseBoardVersion = bbVer,
            BiosVendor = biosVendor,
            BiosVersion = biosVer,
            BiosReleaseDate = biosDate,
            CpuName = cpuName,
            CpuVendor = cpuVendor,
            Gpus = gpus,
            TotalRamGb = ramGb,
            IsElevated = AdminHelper.IsElevated(),
            CollectedAt = DateTimeOffset.Now
        };
    }

    private (IReadOnlyList<InstalledDriver>, IReadOnlyList<MissingDeviceItem>) ScanDevicesInternal(
        SystemHardwareInfo? sysInfo,
        CancellationToken ct)
    {
        sysInfo ??= CollectSystemHardwareInfo(ct);

        var signedByInstance = new System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var pnpEntities = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Name, string Status, uint ErrorCode, string Manufacturer, string ClassName, string ClassGuid)>(StringComparer.OrdinalIgnoreCase);

        // Execute the two heavy WMI enumerations in parallel
        Parallel.Invoke(
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 },
            () =>
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT DeviceID, DeviceName, Manufacturer, DriverProviderName, DriverVersion, DriverDate, InfName, DeviceClass, ClassGuid, HardWareID, CompatID, IsSigned FROM Win32_PnPSignedDriver");
                    using var collection = searcher.Get();
                    foreach (ManagementBaseObject item in collection)
                    {
                        using (item)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (item is not ManagementObject obj) continue;
                            var id = GetStr(obj, "DeviceID");
                            if (string.IsNullOrWhiteSpace(id)) continue;

                            signedByInstance[id] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["DeviceName"] = GetStr(obj, "DeviceName"),
                                ["Manufacturer"] = GetStr(obj, "Manufacturer"),
                                ["DriverProviderName"] = GetStr(obj, "DriverProviderName"),
                                ["DriverVersion"] = GetStr(obj, "DriverVersion"),
                                ["DriverDate"] = GetStr(obj, "DriverDate"),
                                ["InfName"] = GetStr(obj, "InfName"),
                                ["DeviceClass"] = GetStr(obj, "DeviceClass"),
                                ["ClassGuid"] = GetStr(obj, "ClassGuid"),
                                ["HardWareID"] = GetStr(obj, "HardWareID"),
                                ["CompatID"] = GetStr(obj, "CompatID"),
                                ["IsSigned"] = GetStr(obj, "IsSigned", "True")
                            };
                        }
                    }
                }
                catch { }
            },
            () =>
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT PNPDeviceID, Name, Status, ConfigManagerErrorCode, Manufacturer, PNPClass, ClassGuid FROM Win32_PnPEntity");
                    using var collection = searcher.Get();
                    foreach (ManagementBaseObject item in collection)
                    {
                        using (item)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (item is not ManagementObject obj) continue;
                            var id = GetStr(obj, "PNPDeviceID");
                            if (string.IsNullOrWhiteSpace(id)) continue;

                            uint errCode = 0;
                            if (obj["ConfigManagerErrorCode"] != null)
                                uint.TryParse(obj["ConfigManagerErrorCode"].ToString(), out errCode);

                            pnpEntities[id] = (
                                GetStr(obj, "Name"),
                                GetStr(obj, "Status", "OK"),
                                errCode,
                                GetStr(obj, "Manufacturer"),
                                GetStr(obj, "PNPClass"),
                                GetStr(obj, "ClassGuid")
                            );
                        }
                    }
                }
                catch { }
            });

        var allInstanceIds = new HashSet<string>(signedByInstance.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var id in pnpEntities.Keys)
            allInstanceIds.Add(id);

        var driversBag = new System.Collections.Concurrent.ConcurrentBag<InstalledDriver>();
        var missingBag = new System.Collections.Concurrent.ConcurrentBag<MissingDeviceItem>();

        // Parallelize per-device Registry Enum, Control\Class, and native cfgmgr32 enrichment
        Parallel.ForEach(
            allInstanceIds,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 12) },
            instanceId =>
            {
                signedByInstance.TryGetValue(instanceId, out var signed);
                bool hasEntity = pnpEntities.TryGetValue(instanceId, out var entity);

                var regEnum = ReadEnumRegistry(instanceId);
                var regClass = string.IsNullOrWhiteSpace(regEnum.DriverKey)
                    ? new ClassRegInfo()
                    : ReadClassRegistry(regEnum.DriverKey);

                var nativeInfo = NativeCfgMgr32.QueryDevNode(instanceId);

                if (!hasEntity && !nativeInfo.Located)
                    return;

                var hwIds = new List<string>(regEnum.HardwareIds);
                if (signed != null && !string.IsNullOrWhiteSpace(signed["HardWareID"]) &&
                    !hwIds.Contains(signed["HardWareID"], StringComparer.OrdinalIgnoreCase))
                {
                    hwIds.Add(signed["HardWareID"]);
                }

                var compatIds = new List<string>(regEnum.CompatibleIds);
                if (signed != null && !string.IsNullOrWhiteSpace(signed["CompatID"]) &&
                    !compatIds.Contains(signed["CompatID"], StringComparer.OrdinalIgnoreCase))
                {
                    compatIds.Add(signed["CompatID"]);
                }

                string signedName = signed?["DeviceName"] ?? string.Empty;
                bool isGenericSignedName = signedName.Equals("Generic software component", StringComparison.OrdinalIgnoreCase) ||
                                           signedName.Equals("Genel yazılım bileşeni", StringComparison.OrdinalIgnoreCase);

                string deviceName = isGenericSignedName
                    ? FirstNonEmpty(
                        regEnum.FriendlyName,
                        hasEntity ? entity.Name : null,
                        signedName,
                        regEnum.DeviceDesc,
                        instanceId)
                    : FirstNonEmpty(
                        signedName,
                        hasEntity ? entity.Name : null,
                        regEnum.FriendlyName,
                        regEnum.DeviceDesc,
                        instanceId);

                string manufacturer = FirstNonEmpty(
                    signed?["Manufacturer"],
                    hasEntity ? entity.Manufacturer : null,
                    regEnum.Manufacturer);

                string provider = FirstNonEmpty(signed?["DriverProviderName"], regClass.ProviderName);
                string version = FirstNonEmpty(signed?["DriverVersion"], regClass.DriverVersion);
                DateTime? driverDate = ParseWmiDate(signed?["DriverDate"]) ?? ParseRegDate(regClass.DriverDate);
                string infName = FirstNonEmpty(signed?["InfName"], regClass.InfPath);
                string matchingId = regClass.MatchingDeviceId;
                string deviceClass = FirstNonEmpty(signed?["DeviceClass"], hasEntity ? entity.ClassName : null, regEnum.ClassName);
                string classGuid = FirstNonEmpty(signed?["ClassGuid"], hasEntity ? entity.ClassGuid : null);
                uint problemCode = nativeInfo.ProblemCode != 0 ? nativeInfo.ProblemCode : (hasEntity ? entity.ErrorCode : 0);
                string pnpStatus = hasEntity ? entity.Status : (problemCode == 0 ? "OK" : "Error");
                bool isSigned = signed == null || !string.Equals(signed["IsSigned"], "False", StringComparison.OrdinalIgnoreCase);

                bool isInbox2006 = driverDate.HasValue && driverDate.Value.Year == 2006 &&
                                   provider.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
                bool isGenericSwComp = infName.Equals("c_swcomponent.inf", StringComparison.OrdinalIgnoreCase) ||
                                       (deviceClass.Equals("SoftwareComponent", StringComparison.OrdinalIgnoreCase) &&
                                        string.IsNullOrWhiteSpace(infName));

                string? cpuMismatchWarning = DetectCpuVendorMismatch(sysInfo.CpuVendor, deviceName, instanceId, hwIds, infName);
                string? subsysVendor = ExtractOemSubsysVendor(hwIds);

                string parentInstanceId = nativeInfo.ParentInstanceId;
                string parentDeviceName = string.Empty;
                if (!string.IsNullOrWhiteSpace(parentInstanceId))
                {
                    if (pnpEntities.TryGetValue(parentInstanceId, out var pEnt) && !string.IsNullOrWhiteSpace(pEnt.Name))
                    {
                        parentDeviceName = pEnt.Name;
                    }
                    else
                    {
                        var pReg = ReadEnumRegistry(parentInstanceId);
                        parentDeviceName = FirstNonEmpty(pReg.FriendlyName, pReg.DeviceDesc);
                    }
                }

                var driver = new InstalledDriver
                {
                    DeviceName = deviceName,
                    InstanceId = instanceId,
                    Manufacturer = manufacturer,
                    DriverProviderName = provider,
                    DriverVersion = version,
                    DriverDate = driverDate,
                    InfName = infName,
                    MatchingDeviceId = matchingId,
                    HardwareIds = hwIds,
                    CompatibleIds = compatIds,
                    DeviceClass = deviceClass,
                    ClassGuid = classGuid,
                    DriverKey = regEnum.DriverKey,
                    ConfigFlags = regEnum.ConfigFlags,
                    ProblemCode = problemCode,
                    DevNodeStatus = nativeInfo.DevNodeStatus,
                    PnPStatus = pnpStatus,
                    NeedsRestart = nativeInfo.NeedsRestart,
                    ExtendedInfs = nativeInfo.ExtendedInfs,
                    ChildDevices = nativeInfo.Children,
                    ParentInstanceId = parentInstanceId,
                    ParentDeviceName = parentDeviceName,
                    IsInbox2006 = isInbox2006,
                    IsGenericSwComponent = isGenericSwComp,
                    CpuVendorMismatchWarning = cpuMismatchWarning,
                    OemSubsysVendorCode = subsysVendor,
                    IsSigned = isSigned
                };

                driversBag.Add(driver);

                var missingItem = EvaluateMissingOrProblemDevice(driver, sysInfo);
                if (missingItem != null)
                    missingBag.Add(missingItem);
            });

        var drivers = driversBag.ToList();
        var missing = missingBag.ToList();

        drivers.Sort((a, b) => string.Compare(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase));
        missing.Sort((a, b) =>
        {
            int cmp = a.Reason.CompareTo(b.Reason);
            return cmp != 0 ? cmp : string.Compare(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase);
        });

        return (drivers, missing);
    }

    public static string? DetectCpuVendorMismatch(
        string cpuVendor,
        string deviceName,
        string instanceId,
        IReadOnlyList<string> hardwareIds,
        string infName)
    {
        if (!string.Equals(cpuVendor, "AMD", StringComparison.OrdinalIgnoreCase))
            return null;

        bool matchesIntelOnly = IntelOnlyComponentHints.Any(h =>
            deviceName.Contains(h, StringComparison.OrdinalIgnoreCase) ||
            instanceId.Contains(h, StringComparison.OrdinalIgnoreCase) ||
            infName.Contains(h, StringComparison.OrdinalIgnoreCase) ||
            hardwareIds.Any(id => id.Contains(h, StringComparison.OrdinalIgnoreCase)));

        if (matchesIntelOnly)
        {
            return "AMD işlemcili sistemde Intel NPU/özel bileşen izi tespit edildi (örn. OVWrapN). Bu aygıta Intel NPU sürücüsü zorla kurulmamalıdır.";
        }

        return null;
    }

    public static MissingDeviceItem? EvaluateMissingOrProblemDevice(InstalledDriver d, SystemHardwareInfo sysInfo)
    {
        bool isCritical = DeviceRemediationService.IsCriticalClass(d.DeviceClass, d.InstanceId);

        // 1. CPU vendor mismatch warning (e.g., Intel NPU OVWrapN on AMD system)
        if (!string.IsNullOrWhiteSpace(d.CpuVendorMismatchWarning))
        {
            bool canDisable = DeviceRemediationService.CanSafelyBackupAndDisable(
                MissingDeviceCategory.CpuVendorMismatch, d.DeviceClass, d.InstanceId, d.ProblemCode);
            string guidance = DeviceRemediationService.BuildRemediationGuidance(
                MissingDeviceCategory.CpuVendorMismatch, d.ProblemCode, d.DeviceName, d.ParentDeviceName);

            return new MissingDeviceItem
            {
                DeviceName = d.DeviceName,
                InstanceId = d.InstanceId,
                Manufacturer = d.Manufacturer,
                DeviceClass = d.DeviceClass,
                InfName = d.InfName,
                DriverProvider = d.DriverProviderName,
                DriverVersion = d.DriverVersion,
                DriverDate = d.DriverDate,
                ProblemCode = d.ProblemCode,
                ProblemDescription = d.ProblemCode == 0
                    ? "Ortak OEM paketinden gelen Intel-özel bileşen izi (Hata Kodu 0 — zararsız yer tutucu)"
                    : DescribeProblemCode(d.ProblemCode),
                Status = d.PnPStatus,
                Reason = MissingDeviceReason.CpuVendorMismatch,
                Category = MissingDeviceCategory.CpuVendorMismatch,
                ReasonLabel = "CPU Üretici Uyumsuzluğu",
                HardwareIds = d.HardwareIds,
                CompatibleIds = d.CompatibleIds,
                ParentInstanceId = d.ParentInstanceId,
                ParentDeviceName = d.ParentDeviceName,
                SuggestedAction = "Intel sürücüsü kurmayın — Yoksayabilir veya yedekleyip devre dışı bırakabilirsiniz",
                RemediationGuidance = guidance,
                WarningNote = guidance,
                IsSearchableInCatalog = false,
                IsHarmlessByDesign = d.ProblemCode == 0 && d.IsGenericSwComponent,
                IsCriticalClass = isCritical,
                CanRestartDevice = false,
                CanBackupAndDisable = canDisable
            };
        }

        // 2. Active Problem / Yellow-Bang device (ConfigManagerErrorCode != 0 or Status != OK)
        if (d.ProblemCode != 0 || (!string.IsNullOrWhiteSpace(d.PnPStatus) && !d.PnPStatus.Equals("OK", StringComparison.OrdinalIgnoreCase)))
        {
            bool isSwComp = d.DeviceClass.Equals("SoftwareComponent", StringComparison.OrdinalIgnoreCase) || d.IsGenericSwComponent;
            var category = isSwComp ? MissingDeviceCategory.OrphanedSwComponent : MissingDeviceCategory.ProblemDevice;
            bool canRestart = DeviceRemediationService.IsRestartableProblemCode(d.ProblemCode);
            bool canDisable = DeviceRemediationService.CanSafelyBackupAndDisable(category, d.DeviceClass, d.InstanceId, d.ProblemCode);
            string guidance = DeviceRemediationService.BuildRemediationGuidance(category, d.ProblemCode, d.DeviceName, d.ParentDeviceName);

            return new MissingDeviceItem
            {
                DeviceName = d.DeviceName,
                InstanceId = d.InstanceId,
                Manufacturer = d.Manufacturer,
                DeviceClass = d.DeviceClass,
                InfName = d.InfName,
                DriverProvider = d.DriverProviderName,
                DriverVersion = d.DriverVersion,
                DriverDate = d.DriverDate,
                ProblemCode = d.ProblemCode,
                ProblemDescription = DescribeProblemCode(d.ProblemCode),
                Status = d.PnPStatus,
                Reason = MissingDeviceReason.ProblemDevice,
                Category = category,
                ReasonLabel = isSwComp ? $"Hatalı Yazılım Bileşeni (Kod {d.ProblemCode})" : $"Hatalı Aygıt (Kod {d.ProblemCode})",
                HardwareIds = d.HardwareIds,
                CompatibleIds = d.CompatibleIds,
                ParentInstanceId = d.ParentInstanceId,
                ParentDeviceName = d.ParentDeviceName,
                SuggestedAction = d.ProblemCode == 28
                    ? "Sürücü kurulu değil — Katalogda Ara & Kur"
                    : (canRestart ? "Aygıtı yeniden başlatın veya Katalogda güncel sürücü arayın" : "Katalogda güncel sürücü arayın"),
                RemediationGuidance = guidance,
                WarningNote = guidance,
                IsSearchableInCatalog = d.HardwareIds.Count > 0,
                IsHarmlessByDesign = false,
                IsCriticalClass = isCritical,
                CanRestartDevice = canRestart,
                CanBackupAndDisable = canDisable
            };
        }

        // 3. Unknown / Driverless physical device
        bool isPhysicalBus = d.InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) ||
                             d.InstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
                             d.InstanceId.StartsWith("HDAUDIO\\", StringComparison.OrdinalIgnoreCase) ||
                             d.InstanceId.StartsWith("ACPI\\", StringComparison.OrdinalIgnoreCase) ||
                             d.InstanceId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase);

        if (isPhysicalBus && string.IsNullOrWhiteSpace(d.InfName) && string.IsNullOrWhiteSpace(d.DriverKey) &&
            !d.DeviceClass.Equals("System", StringComparison.OrdinalIgnoreCase) &&
            !d.DeviceClass.Equals("Volume", StringComparison.OrdinalIgnoreCase))
        {
            string guidance = DeviceRemediationService.BuildRemediationGuidance(
                MissingDeviceCategory.UnknownDriverless, 28, d.DeviceName, d.ParentDeviceName);

            return new MissingDeviceItem
            {
                DeviceName = d.DeviceName,
                InstanceId = d.InstanceId,
                Manufacturer = d.Manufacturer,
                DeviceClass = string.IsNullOrWhiteSpace(d.DeviceClass) ? "Unknown" : d.DeviceClass,
                InfName = d.InfName,
                DriverProvider = d.DriverProviderName,
                DriverVersion = d.DriverVersion,
                DriverDate = d.DriverDate,
                ProblemCode = d.ProblemCode,
                ProblemDescription = "Sürücü atanmamış fiziksel aygıt",
                Status = d.PnPStatus,
                Reason = MissingDeviceReason.UnknownDriverless,
                Category = MissingDeviceCategory.UnknownDriverless,
                ReasonLabel = "Sürücüsüz / Bilinmeyen Aygıt",
                HardwareIds = d.HardwareIds,
                CompatibleIds = d.CompatibleIds,
                ParentInstanceId = d.ParentInstanceId,
                ParentDeviceName = d.ParentDeviceName,
                SuggestedAction = "Microsoft Update Catalog üzerinde HWID ile ara",
                RemediationGuidance = guidance,
                WarningNote = guidance,
                IsSearchableInCatalog = d.HardwareIds.Count > 0,
                IsHarmlessByDesign = false,
                IsCriticalClass = isCritical,
                CanRestartDevice = false,
                CanBackupAndDisable = false
            };
        }

        // 4. Empty generic SoftwareComponent (c_swcomponent.inf) with ProblemCode == 0 (By-Design Windows 11 DCH null placeholder)
        if (d.IsGenericSwComponent)
        {
            string guidance = DeviceRemediationService.BuildRemediationGuidance(
                MissingDeviceCategory.ByDesignEmptySwComponent, 0, d.DeviceName, d.ParentDeviceName);

            return new MissingDeviceItem
            {
                DeviceName = d.DeviceName,
                InstanceId = d.InstanceId,
                Manufacturer = d.Manufacturer,
                DeviceClass = d.DeviceClass,
                InfName = d.InfName,
                DriverProvider = d.DriverProviderName,
                DriverVersion = d.DriverVersion,
                DriverDate = d.DriverDate,
                ProblemCode = d.ProblemCode,
                ProblemDescription = "Tasarım gereği boş Windows 11 DCH yazılım bileşeni (c_swcomponent.inf · Hata Kodu 0)",
                Status = d.PnPStatus,
                Reason = MissingDeviceReason.GenericSwComponent,
                Category = MissingDeviceCategory.ByDesignEmptySwComponent,
                ReasonLabel = "Bilgi · Boş DCH Bileşeni",
                HardwareIds = d.HardwareIds,
                CompatibleIds = d.CompatibleIds,
                ParentInstanceId = d.ParentInstanceId,
                ParentDeviceName = d.ParentDeviceName,
                SuggestedAction = "Genellikle zararsızdır — Katalogda kontrol edebilir veya Yoksayabilirsiniz",
                RemediationGuidance = guidance,
                InfoNote = guidance,
                IsSearchableInCatalog = d.HardwareIds.Count > 0,
                IsHarmlessByDesign = true,
                IsCriticalClass = false,
                CanRestartDevice = false,
                CanBackupAndDisable = false
            };
        }

        // 5. Real physical hardware stuck on Microsoft 2006 inbox driver
        if (d.IsInbox2006 && isPhysicalBus && NotableHardwareClasses.Contains(d.DeviceClass))
        {
            bool isStandardSafeInbox = SafeInboxDeviceNamePatterns.Any(p =>
                d.DeviceName.Contains(p, StringComparison.OrdinalIgnoreCase));
            bool isNonMicrosoftHardware = !string.IsNullOrWhiteSpace(d.HardwareIds.FirstOrDefault()) &&
                                          !d.InstanceId.StartsWith("PCI\\VEN_8086&DEV_0000", StringComparison.OrdinalIgnoreCase) &&
                                          (d.InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) ||
                                           d.InstanceId.StartsWith("HDAUDIO\\", StringComparison.OrdinalIgnoreCase) ||
                                           d.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
                                           d.DeviceClass.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
                                           d.DeviceClass.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                                           d.DeviceClass.Equals("Biometric", StringComparison.OrdinalIgnoreCase));

            if (!isStandardSafeInbox && isNonMicrosoftHardware)
            {
                return new MissingDeviceItem
                {
                    DeviceName = d.DeviceName,
                    InstanceId = d.InstanceId,
                    Manufacturer = d.Manufacturer,
                    DeviceClass = d.DeviceClass,
                    InfName = d.InfName,
                    DriverProvider = d.DriverProviderName,
                    DriverVersion = d.DriverVersion,
                    DriverDate = d.DriverDate,
                    ProblemCode = d.ProblemCode,
                    ProblemDescription = "2006 Microsoft genel (inbox) sürücüsü kullanılıyor",
                    Status = d.PnPStatus,
                    Reason = MissingDeviceReason.Inbox2006Driver,
                    Category = MissingDeviceCategory.Inbox2006Driver,
                    ReasonLabel = "Microsoft 2006 Genel Sürücü",
                    HardwareIds = d.HardwareIds,
                    CompatibleIds = d.CompatibleIds,
                    ParentInstanceId = d.ParentInstanceId,
                    ParentDeviceName = d.ParentDeviceName,
                    SuggestedAction = "Üretici / Microsoft Update Catalog sürücüsünü ara",
                    RemediationGuidance = "Donanım üreticisinin özel sürücüsü yerine Windows yerleşik 2006 sürücüsü yüklü; Katalogda güncel üretici sürücüsü arayın.",
                    InfoNote = "Donanım üreticisinin özel sürücüsü yerine Windows yerleşik 2006 sürücüsü yüklü.",
                    IsSearchableInCatalog = d.HardwareIds.Count > 0,
                    IsHarmlessByDesign = false,
                    IsCriticalClass = isCritical,
                    CanRestartDevice = false,
                    CanBackupAndDisable = false
                };
            }
        }

        return null;
    }

    public static string? ExtractOemSubsysVendor(IReadOnlyList<string> hardwareIds)
    {
        foreach (var id in hardwareIds)
        {
            var m = SubsysVendorRegex.Match(id);
            if (m.Success)
                return m.Groups[1].Value.ToUpperInvariant();
        }
        return null;
    }

    public static string DescribeProblemCode(uint code) => code switch
    {
        0 => "Sorun yok",
        1 => "Aygıt doğru yapılandırılmamış (Kod 1)",
        10 => "Aygıt başlatılamıyor (Kod 10)",
        12 => "Yeterli boş kaynak yok (Kod 12)",
        14 => "Yeniden başlatma gerekli (Kod 14)",
        18 => "Sürücü yeniden yüklenmeli (Kod 18)",
        19 => "Kayıt defteri yapılandırma bilgisi bozuk (Kod 19)",
        22 => "Aygıt devre dışı bırakılmış (Kod 22)",
        28 => "Bu aygıtın sürücüleri yüklenmemiş (Kod 28)",
        31 => "Gerekli sürücüler yüklenemediği için çalışmıyor (Kod 31)",
        39 => "Aygıt sürücüsü yüklenemedi (Kod 39)",
        43 => "Windows bu aygıtı sorun bildirdiği için durdurdu (Kod 43)",
        45 => "Aygıt şu anda bağlı değil (Kod 45)",
        52 => "Sürücünün dijital imzası doğrulanamıyor (Kod 52)",
        _ => $"PnP Hata Kodu {code}"
    };

    private sealed record EnumRegInfo(
        string DriverKey,
        uint ConfigFlags,
        string FriendlyName,
        string DeviceDesc,
        string Manufacturer,
        string ClassName,
        IReadOnlyList<string> HardwareIds,
        IReadOnlyList<string> CompatibleIds);

    private sealed class ClassRegInfo
    {
        public string MatchingDeviceId { get; init; } = string.Empty;
        public string DriverVersion { get; init; } = string.Empty;
        public string DriverDate { get; init; } = string.Empty;
        public string ProviderName { get; init; } = string.Empty;
        public string InfPath { get; init; } = string.Empty;
    }

    private static EnumRegInfo ReadEnumRegistry(string instanceId)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
            if (key == null)
                return new EnumRegInfo("", 0, "", "", "", "", Array.Empty<string>(), Array.Empty<string>());

            var driverKey = key.GetValue("Driver")?.ToString() ?? string.Empty;
            uint configFlags = 0;
            if (key.GetValue("ConfigFlags") is int cf) configFlags = unchecked((uint)cf);
            else if (key.GetValue("ConfigFlags") is uint ucf) configFlags = ucf;

            var friendly = CleanRegString(key.GetValue("FriendlyName")?.ToString());
            var desc = CleanRegString(key.GetValue("DeviceDesc")?.ToString());
            var mfg = CleanRegString(key.GetValue("Mfg")?.ToString());
            var cls = key.GetValue("Class")?.ToString() ?? string.Empty;
            var hwIds = ReadMultiString(key, "HardwareID");
            var compatIds = ReadMultiString(key, "CompatibleIDs");

            return new EnumRegInfo(driverKey, configFlags, friendly, desc, mfg, cls, hwIds, compatIds);
        }
        catch
        {
            return new EnumRegInfo("", 0, "", "", "", "", Array.Empty<string>(), Array.Empty<string>());
        }
    }

    private static ClassRegInfo ReadClassRegistry(string driverKey)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driverKey}");
            if (key == null) return new ClassRegInfo();

            return new ClassRegInfo
            {
                MatchingDeviceId = key.GetValue("MatchingDeviceId")?.ToString() ?? string.Empty,
                DriverVersion = key.GetValue("DriverVersion")?.ToString() ?? string.Empty,
                DriverDate = key.GetValue("DriverDate")?.ToString() ?? string.Empty,
                ProviderName = key.GetValue("ProviderName")?.ToString() ?? string.Empty,
                InfPath = key.GetValue("InfPath")?.ToString() ?? string.Empty
            };
        }
        catch
        {
            return new ClassRegInfo();
        }
    }

    private static IReadOnlyList<string> ReadMultiString(RegistryKey key, string valueName)
    {
        var val = key.GetValue(valueName);
        if (val is string[] arr)
            return arr.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (val is string s && !string.IsNullOrWhiteSpace(s))
            return new[] { s.Trim() };
        return Array.Empty<string>();
    }

    private static string CleanRegString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        int semi = raw.LastIndexOf(';');
        return semi >= 0 && semi + 1 < raw.Length ? raw[(semi + 1)..].Trim() : raw.Trim();
    }

    private static void QueryWmiSingle(string query, Action<ManagementObject> handler)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            using var collection = searcher.Get();
            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    if (item is ManagementObject obj)
                    {
                        handler(obj);
                        break;
                    }
                }
            }
        }
        catch { }
    }

    private static string GetStr(ManagementObject obj, string prop, string fallback = "")
    {
        try
        {
            var val = obj[prop]?.ToString()?.Trim();
            return string.IsNullOrWhiteSpace(val) ? fallback : val;
        }
        catch
        {
            return fallback;
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        return string.Empty;
    }

    private static DateTime? ParseWmiDate(string? wmiDate)
    {
        if (string.IsNullOrWhiteSpace(wmiDate) || wmiDate.Length < 8)
            return null;
        if (DateTime.TryParseExact(wmiDate[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt;
        return null;
    }

    private static DateTime? ParseRegDate(string? regDate)
    {
        if (string.IsNullOrWhiteSpace(regDate)) return null;
        if (DateTime.TryParse(regDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt;
        return null;
    }
}

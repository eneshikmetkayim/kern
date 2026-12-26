using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class DeviceRemediationTests
{
    [Theory]
    [InlineData("DiskDrive", "SCSI\\DISK&VEN_NVME", true)]
    [InlineData("SCSIAdapter", "PCI\\VEN_15B7", true)]
    [InlineData("Keyboard", "ACPI\\PNP0303", true)]
    [InlineData("USB", "PCI\\VEN_1022&DEV_15E0", true)]
    [InlineData("Display", "PCI\\VEN_10DE&DEV_2820", true)]
    [InlineData("Net", "PCI\\VEN_10EC&DEV_8168", true)]
    [InlineData("SoftwareComponent", "SWD\\DRIVERENUM\\REALTEKOVWRAPN", false)]
    [InlineData("MEDIA", "HDAUDIO\\FUNC_01&VEN_10EC", false)]
    public void IsCriticalClass_StrictlyProtectsBootStorageInputDisplayAndNetwork(
        string deviceClass, string instanceId, bool expectedCritical)
    {
        Assert.Equal(expectedCritical, DeviceRemediationService.IsCriticalClass(deviceClass, instanceId));
    }

    [Fact]
    public void EvaluateMissingOrProblemDevice_ClassifiesByDesignEmptySwComponentWithParentHardware()
    {
        var sys = new SystemHardwareInfo { CpuVendor = "AMD" };
        var amdcp = new InstalledDriver
        {
            DeviceName = "Genel yazılım bileşeni",
            InstanceId = @"SWD\DRIVERENUM\AMDCP&5&47A701A&0",
            DeviceClass = "SoftwareComponent",
            InfName = "c_swcomponent.inf",
            DriverProviderName = "Microsoft",
            ProblemCode = 0,
            PnPStatus = "OK",
            IsGenericSwComponent = true,
            ParentInstanceId = @"PCI\VEN_1002&DEV_1900&SUBSYS_8C75103C&REV_C5\4&98c38a&0&0041",
            ParentDeviceName = "AMD Radeon(TM) Graphics",
            HardwareIds = new[] { @"SWC\AMDCP-26.20-769c9cb8" }
        };

        var item = HardwareInventoryService.EvaluateMissingOrProblemDevice(amdcp, sys);

        Assert.NotNull(item);
        Assert.Equal(MissingDeviceCategory.ByDesignEmptySwComponent, item!.Category);
        Assert.True(item.IsHarmlessByDesign);
        Assert.False(item.IsCriticalClass);
        Assert.False(item.CanBackupAndDisable);
        Assert.True(item.IsSearchableInCatalog);
        Assert.Equal("AMD Radeon(TM) Graphics", item.ParentDeviceName);
        Assert.Null(item.WarningNote);
        Assert.NotNull(item.InfoNote);
        Assert.Contains("AMD Radeon(TM) Graphics", item.InfoNote);
    }

    [Fact]
    public void EvaluateMissingOrProblemDevice_ClassifiesRealtekOvWrapNAsNonCriticalCpuMismatchWithSafeDisableOption()
    {
        var sys = new SystemHardwareInfo { CpuVendor = "AMD" };
        var ovWrap = new InstalledDriver
        {
            DeviceName = "Realtek OVWrapN Component",
            InstanceId = @"SWD\DRIVERENUM\{C3A63EDD-2D27-4B66-B155-5E94B43D926A}#REALTEKOVWRAPN&6&1AB33542&0",
            DeviceClass = "SoftwareComponent",
            InfName = "c_swcomponent.inf",
            ProblemCode = 0,
            PnPStatus = "OK",
            IsGenericSwComponent = true,
            ParentDeviceName = "Realtek(R) Audio",
            CpuVendorMismatchWarning = HardwareInventoryService.DetectCpuVendorMismatch(
                "AMD", "Realtek OVWrapN Component", @"SWD\DRIVERENUM\REALTEKOVWRAPN", new[] { @"SWC\VEN_10EC&OVID_0010" }, "c_swcomponent.inf"),
            HardwareIds = new[] { @"SWC\VEN_10EC&OVID_0010" }
        };

        var item = HardwareInventoryService.EvaluateMissingOrProblemDevice(ovWrap, sys);

        Assert.NotNull(item);
        Assert.Equal(MissingDeviceCategory.CpuVendorMismatch, item!.Category);
        Assert.False(item.IsSearchableInCatalog);
        Assert.True(item.CanBackupAndDisable);
        Assert.False(item.IsCriticalClass);
        Assert.Equal("Realtek(R) Audio", item.ParentDeviceName);
        Assert.Contains("Realtek(R) Audio", item.WarningNote);
    }

    [Theory]
    [InlineData(10u, true, false)]
    [InlineData(28u, false, false)]
    [InlineData(31u, true, false)]
    [InlineData(43u, true, false)]
    [InlineData(39u, false, true)]
    [InlineData(52u, false, true)]
    public void EvaluateMissingOrProblemDevice_MapsErrorCodesToSafeRemediationActions(
        uint problemCode, bool expectedCanRestart, bool expectedCanDisableNonCritical)
    {
        var sys = new SystemHardwareInfo { CpuVendor = "AMD" };
        var dev = new InstalledDriver
        {
            DeviceName = "Aux Sensor Device",
            InstanceId = @"ACPI\TEST0001\0",
            DeviceClass = "Sensor",
            ProblemCode = problemCode,
            PnPStatus = "Error",
            HardwareIds = new[] { @"ACPI\TEST0001" }
        };

        var item = HardwareInventoryService.EvaluateMissingOrProblemDevice(dev, sys);

        Assert.NotNull(item);
        Assert.Equal(MissingDeviceCategory.ProblemDevice, item!.Category);
        Assert.Equal(expectedCanRestart, item.CanRestartDevice);
        Assert.Equal(expectedCanDisableNonCritical, item.CanBackupAndDisable);
        Assert.Contains($"Kod {problemCode}", item.RemediationGuidance);
    }

    [Fact]
    public void AppSettingsService_PersistsIgnoredDeviceIdsCleanly()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"kern-settings-test-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new AppSettingsService(tempPath);
            var settings = new AppSettings
            {
                IgnoredDeviceIds = new List<string>
                {
                    @"SWD\DRIVERENUM\AMDCP&5&47A701A&0",
                    @"SWD\DRIVERENUM\REALTEKOVWRAPN"
                }
            };
            svc.Save(settings);

            var loaded = svc.Load();
            Assert.Equal(2, loaded.IgnoredDeviceIds.Count);
            Assert.Contains(@"SWD\DRIVERENUM\AMDCP&5&47A701A&0", loaded.IgnoredDeviceIds);
            Assert.Contains(@"SWD\DRIVERENUM\REALTEKOVWRAPN", loaded.IgnoredDeviceIds);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}

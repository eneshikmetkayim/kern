using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class CabAndInfVerificationTests
{
    [Fact]
    public void VerifyInfContentForDevice_RejectsSynaptics19_6_45_13MissingSYNA32FB()
    {
        var localTouchpad = new InstalledDriver
        {
            DeviceName = "Synaptics Precision Touchpad Filter Driver",
            DeviceClass = "Mouse",
            MatchingDeviceId = "ACPI\\VEN_SYNA&DEV_32FB",
            HardwareIds = new[] { "ACPI\\VEN_SYNA&DEV_32FB", "ACPI\\SYNA32FB", "*SYNA32FB" }
        };

        // Simulated Synaptics 19.6.45.13 INF missing SYNA32FB
        string synapticsInfMissingTarget = """
        [Version]
        Signature="$WINDOWS NT$"
        Class=Mouse
        DriverVer=09/10/2025,19.6.45.13

        [Manufacturer]
        %SynMfg%=SynMfg,NTamd64

        [SynMfg.NTamd64]
        %Syn.DeviceDesc%=Syn_Inst, ACPI\VEN_SYNA&DEV_3200
        %Syn.DeviceDesc%=Syn_Inst, ACPI\VEN_SYNA&DEV_3210
        %Syn.DeviceDesc%=Syn_Inst, ACPI\SYNA7DB5
        """;

        var (matched, _, reason) = CabVerificationService.VerifyInfContentForDevice(synapticsInfMissingTarget, localTouchpad, "AMD");

        Assert.False(matched);
        Assert.NotNull(reason);
        Assert.Contains("SYNA32FB", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VerifyInfContentForDevice_AcceptsInfContainingExactLocalHwidUnderAmd64Section()
    {
        var localTouchpad = new InstalledDriver
        {
            DeviceName = "Synaptics Precision Touchpad Filter Driver",
            MatchingDeviceId = "ACPI\\VEN_SYNA&DEV_32FB",
            HardwareIds = new[] { "ACPI\\VEN_SYNA&DEV_32FB", "ACPI\\SYNA32FB" }
        };

        string validInf = """
        [Version]
        Signature="$WINDOWS NT$"
        Class=Mouse

        [Manufacturer]
        %SynMfg%=SynMfg,NTamd64.10.0

        [SynMfg.NTamd64.10.0]
        %Syn.DeviceDesc%=Syn_Inst, ACPI\VEN_SYNA&DEV_32FB
        """;

        var (matched, matchedHwid, rejection) = CabVerificationService.VerifyInfContentForDevice(validInf, localTouchpad, "AMD");

        Assert.True(matched);
        Assert.Equal("ACPI\\VEN_SYNA&DEV_32FB", matchedHwid);
        Assert.Null(rejection);
    }

    [Fact]
    public void VerifyInfContentForDevice_RejectsIntelNpuOvWrapNOnAmdSystem()
    {
        var amdDevice = new InstalledDriver
        {
            DeviceName = "Generic Software Component",
            DeviceClass = "SoftwareComponent",
            HardwareIds = new[] { "SWC\\VEN_1022&DEV_OVWRAPN" }
        };

        string intelNpuInf = """
        [Version]
        Signature="$WINDOWS NT$"
        Class=SoftwareComponent

        [Manufacturer]
        %Intel%=IntelModels,NTamd64

        [IntelModels.NTamd64]
        ; OpenVINO Intel NPU wrapper component
        %OVWrapN.Desc%=OVWrapN_Install, SWC\VEN_1022&DEV_OVWRAPN
        """;

        var (matchedOnAmd, _, reason) = CabVerificationService.VerifyInfContentForDevice(intelNpuInf, amdDevice, "AMD");

        Assert.False(matchedOnAmd);
        Assert.NotNull(reason);
        Assert.Contains("OVWrapN", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HardwareInventoryService_FlagsIntelNpuOvWrapNOnAmdCpuAsCpuVendorMismatch()
    {
        var amdSys = new SystemHardwareInfo
        {
            CpuName = "AMD Ryzen 7 8845HS w/ Radeon 780M Graphics",
            CpuVendor = "AMD"
        };

        string? warning = HardwareInventoryService.DetectCpuVendorMismatch(
            amdSys.CpuVendor,
            "OpenVINO OVWrapN NPU Component",
            "SWD\\DRIVERENUM\\OVWRAPN_0001",
            new[] { "SWC\\OVWrapN" },
            "c_swcomponent.inf");

        Assert.NotNull(warning);

        var driver = new InstalledDriver
        {
            DeviceName = "OpenVINO OVWrapN NPU Component",
            InstanceId = "SWD\\DRIVERENUM\\OVWRAPN_0001",
            DeviceClass = "SoftwareComponent",
            InfName = "c_swcomponent.inf",
            HardwareIds = new[] { "SWC\\OVWrapN" },
            IsGenericSwComponent = true,
            CpuVendorMismatchWarning = warning
        };

        var missing = HardwareInventoryService.EvaluateMissingOrProblemDevice(driver, amdSys);
        Assert.NotNull(missing);
        Assert.Equal(MissingDeviceReason.CpuVendorMismatch, missing!.Reason);
        Assert.False(missing.IsSearchableInCatalog);
    }

    [Fact]
    public void VerifyInfContentForDevice_IgnoresArm64OnlyModelSections()
    {
        var device = new InstalledDriver
        {
            DeviceName = "Realtek PCIe GbE",
            HardwareIds = new[] { "PCI\\VEN_10EC&DEV_8168" }
        };

        string arm64OnlyInf = """
        [Version]
        Signature="$WINDOWS NT$"

        [Manufacturer]
        %Realtek%=RTK,NTarm64

        [RTK.NTarm64]
        %RTK.Desc%=RTK_Inst, PCI\VEN_10EC&DEV_8168
        """;

        var (matched, _, _) = CabVerificationService.VerifyInfContentForDevice(arm64OnlyInf, device, "AMD");
        Assert.False(matched);
    }
}

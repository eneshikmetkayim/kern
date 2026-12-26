using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class MatchingAuditTests
{
    [Fact]
    public void ParseSearchResultsHtml_StripsHiddenSortBytesFromSizeCell()
    {
        string html = """
            <table>
              <tr id="f931da6c-f82a-497a-ac26-72bbcbd8ca28_R0">
                <td></td>
                <td><a href="#">Advanced Micro Devices MEDIA Driver Update (10.0.1.42)</a></td>
                <td>Windows 11 Client, version 24H2 and later, Servicing Drivers</td>
                <td>Drivers (Sound)</td>
                <td>11/3/2025</td>
                <td>10.0.1.42</td>
                <td><span id="size0">117 KB</span><span id="orig0" style="display:none">120614</span></td>
              </tr>
            </table>
            """;

        var items = UpdateCatalogService.ParseSearchResultsHtml(html);
        Assert.Single(items);
        Assert.Equal("117 KB", items[0].SizeText);
        Assert.DoesNotContain("120614", items[0].SizeText);
        Assert.True(items[0].SizeBytes > 100_000);
    }

    [Fact]
    public void ParseScopedViewHtml_ExtractsArchitectureFromArchDivTextNode()
    {
        string html = """
            <div id="archDiv">
                <span id="ScopedViewHandler_labelArchitecture_Separator" class="labelTitle">Architecture:</span>
                AMD64
            </div>
            <span id="ScopedViewHandler_driverClass">Sound</span>
            <span id="ScopedViewHandler_version">10.0.1.42</span>
            <div id="driverhwIDs"><div>HDAUDIO\FUNC_01&amp;VEN_1002&amp;DEV_AA01&amp;SUBSYS_00AA0100&amp;REV_1008</div></div>
            """;

        var meta = UpdateCatalogService.ParseScopedViewHtml(html);
        Assert.Equal("AMD64", meta.Architecture);
        Assert.Equal("Sound", meta.DriverClass);
        Assert.Equal("10.0.1.42", meta.Version);
        Assert.Contains(@"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008", meta.HardwareIds);
    }

    [Fact]
    public void IsProductOsCompatible_RejectsServerOnlyLegacyAndMobile_AcceptsWin11Client()
    {
        Assert.True(UpdateCatalogService.IsProductOsCompatible("Windows 11 Client, version 25H2 and later, Servicing Drivers", "AMD Driver"));
        Assert.True(UpdateCatalogService.IsProductOsCompatible("Windows 10, Vibranium and later, Servicing Drivers", "Realtek Net"));

        Assert.False(UpdateCatalogService.IsProductOsCompatible("Windows Server 2022, Servicing Drivers", "Server Only NIC"));
        Assert.False(UpdateCatalogService.IsProductOsCompatible("Windows 7, Windows 8.1", "Legacy Audio Driver"));
        Assert.False(UpdateCatalogService.IsProductOsCompatible("Windows 10 Mobile", "Mobile Sensor"));
        Assert.False(UpdateCatalogService.IsProductOsCompatible("Windows HoloLens", "HoloLens Driver"));
    }

    [Fact]
    public void ResolveOemBadge_HandlesHdaudioInvertedSubsysWithoutBogusOem0100()
    {
        // AMD HDMI Audio reference codec SUBSYS_00AA0100 is Universal, NOT OEM (0100)!
        Assert.Equal("Universal", UpdateCatalogService.ResolveOemBadge(@"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008", "103C"));
        // HDAUDIO OEM-specific Sony 104D or HP 103C uses upper 16 bits
        Assert.Equal("HP OEM", UpdateCatalogService.ResolveOemBadge(@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0245&SUBSYS_103C8C75&REV_1000", "103C"));
        // PCI SUBSYS uses low 16 bits for OEM vendor ID
        Assert.Equal("HP OEM", UpdateCatalogService.ResolveOemBadge(@"PCI\VEN_10EC&DEV_8168&SUBSYS_8C75103C&REV_16", "103C"));
        Assert.Equal("Lenovo OEM", UpdateCatalogService.ResolveOemBadge(@"PCI\VEN_10EC&DEV_8168&SUBSYS_50A117AA&REV_16", "103C"));
    }

    [Fact]
    public void VerifyInfContentForDevice_RejectsClassExtensionAndFutureOsBuild_AcceptsAmdHdAudio10_0_1_42()
    {
        var amdAudio = new InstalledDriver
        {
            DeviceName = "AMD High Definition Audio Device",
            MatchingDeviceId = @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008",
            HardwareIds = new[] { @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008" }
        };

        string extensionInf = """
            [Version]
            Signature="$Windows NT$"
            Class=Extension
            [Manufacturer]
            %AMD%=AMD,NTamd64.10.0.1..22621
            [AMD.NTamd64.10.0.1..22621]
            %Desc% = ExtInstall, HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008
            """;
        var extRes = CabVerificationService.VerifyInfContentForDevice(extensionInf, amdAudio, "AMD", localOsBuild: 26300);
        Assert.False(extRes.IsMatch);
        Assert.Contains("Extension", extRes.RejectionReason ?? "");

        string futureBuildInf = """
            [Version]
            Signature="$Windows NT$"
            Class=MEDIA
            [Manufacturer]
            %AMD%=AMD,NTamd64.10.0.1..29999
            [AMD.NTamd64.10.0.1..29999]
            %Desc% = HDAudioInstall, HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008
            """;
        var futureRes = CabVerificationService.VerifyInfContentForDevice(futureBuildInf, amdAudio, "AMD", localOsBuild: 26300);
        Assert.False(futureRes.IsMatch);

        string validAmd10_0_1_42 = """
            [Version]
            Signature="$Windows NT$"
            Class=MEDIA
            DriverVer=11/04/2025,10.0.1.42
            [Manufacturer]
            %AMD%=AMD,NTamd64.10.0.1..22621
            [AMD.NTamd64.10.0.1..22621]
            %HdAudioDeviceDescription% = HDAudioInstallwNxt, HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008
            """;
        var okRes = CabVerificationService.VerifyInfContentForDevice(validAmd10_0_1_42, amdAudio, "AMD", localOsBuild: 26300);
        Assert.True(okRes.IsMatch);
    }
}

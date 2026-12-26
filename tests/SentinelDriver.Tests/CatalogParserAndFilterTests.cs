using System.Text;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class CatalogParserAndFilterTests
{
    [Fact]
    public void ParseSearchResultsHtml_ExtractsAllCatalogColumnsCorrectly()
    {
        string html = """
        <table id="ctl00_catalogBody_updateMatches">
          <tr id="11111111-2222-3333-4444-555555555555_R0">
            <td><input type="checkbox" /></td>
            <td><a href="javascript:void(0)">Realtek - Net - 1168.22.1105.2025</a></td>
            <td>Windows 11, version 24H2 and later</td>
            <td>Drivers (Networking)</td>
            <td>11/15/2025</td>
            <td>1168.22.1105.2025</td>
            <td>1.4 MB</td>
          </tr>
          <tr id="aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee_R1">
            <td><input type="checkbox" /></td>
            <td><a href="javascript:void(0)">Realtek - Extension - 6.0.9999.1</a></td>
            <td>Windows 11</td>
            <td>Drivers (Extension)</td>
            <td>12/01/2025</td>
            <td>6.0.9999.1</td>
            <td>240 KB</td>
          </tr>
        </table>
        """;

        var rows = UpdateCatalogService.ParseSearchResultsHtml(html);

        Assert.Equal(2, rows.Count);
        Assert.Equal("11111111-2222-3333-4444-555555555555", rows[0].UpdateId);
        Assert.Equal("1168.22.1105.2025", rows[0].Version);
        Assert.False(rows[0].IsExtensionPackage);
        Assert.Equal("Windows 11 24H2", rows[0].TargetWindowsVersion);
        Assert.True(rows[0].SizeBytes > 1_000_000);

        Assert.True(rows[1].IsExtensionPackage);
    }

    [Fact]
    public void ExtractBalancedDivHardwareIds_Parses25NestedDivsWithoutTruncating()
    {
        var sb = new StringBuilder();
        sb.Append("<div id=\"ScopedViewHandler_details\"><div id=\"driverhwIDs\" class=\"hwList\">");
        sb.Append("<div>Hardware IDs:</div>");
        for (int i = 1; i <= 25; i++)
        {
            sb.Append($"<div class=\"hwidRow\"><div>PCI\\VEN_10EC&amp;DEV_8168&amp;SUBSYS_{i:X4}103C</div></div>");
        }
        sb.Append("</div><div id=\"afterSection\">PCI\\VEN_9999&amp;DEV_9999</div></div>");

        var hwids = UpdateCatalogService.ExtractBalancedDivHardwareIds(sb.ToString(), "driverhwIDs");

        Assert.Equal(25, hwids.Count);
        Assert.Contains("PCI\\VEN_10EC&DEV_8168&SUBSYS_0001103C", hwids);
        Assert.Contains("PCI\\VEN_10EC&DEV_8168&SUBSYS_0019103C", hwids);
        Assert.DoesNotContain("PCI\\VEN_9999&DEV_9999", hwids);
    }

    [Fact]
    public void EvaluateCandidate_RejectsArm64AndX86OnlyOnAmd64System()
    {
        var device = new InstalledDriver
        {
            DeviceName = "Realtek Gaming GbE Family Controller",
            DeviceClass = "Net",
            DriverVersion = "1168.18.420.2024",
            HardwareIds = new[] { "PCI\\VEN_10EC&DEV_8168&SUBSYS_8C75103C", "PCI\\VEN_10EC&DEV_8168" }
        };

        var raw = new CatalogCandidate
        {
            UpdateId = "arm64-id",
            Title = "Realtek - Net - 1168.22.1105.2025",
            Version = "1168.22.1105.2025",
            Products = "Windows 11 ARM64"
        };

        var armMeta = new UpdateCatalogService.CatalogDetailMetadata(
            "ARM64", "Net", "Realtek", "Realtek GbE", "1168.22.1105.2025",
            new[] { "PCI\\VEN_10EC&DEV_8168" });

        var evalArm = UpdateCatalogService.EvaluateCandidate(device, raw, armMeta, "AMD64", "103C");
        Assert.Equal(DriverComparisonStatus.Incompatible, evalArm.ComparisonStatus);

        var x86Meta = armMeta with { Architecture = "X86" };
        var evalX86 = UpdateCatalogService.EvaluateCandidate(device, raw with { Products = "Windows 11" }, x86Meta, "AMD64", "103C");
        Assert.Equal(DriverComparisonStatus.Incompatible, evalX86.ComparisonStatus);

        var amd64Meta = armMeta with { Architecture = "AMD64" };
        var evalAmd64 = UpdateCatalogService.EvaluateCandidate(device, raw with { Products = "Windows 11" }, amd64Meta, "AMD64", "103C");
        Assert.Equal(DriverComparisonStatus.UpdateAvailable, evalAmd64.ComparisonStatus);
    }

    [Fact]
    public void EvaluateCandidate_RejectsExtensionPackagesFromBaseDriverComparison()
    {
        var device = new InstalledDriver
        {
            DeviceName = "Realtek Audio",
            DeviceClass = "MEDIA",
            DriverVersion = "6.0.9500.1",
            HardwareIds = new[] { "HDAUDIO\\FUNC_01&VEN_10EC&DEV_0245&SUBSYS_103C8C75" }
        };

        var raw = new CatalogCandidate
        {
            UpdateId = "ext-id",
            Title = "HP Inc. - Extension - 6.0.9800.1",
            Classification = "Drivers (Extension)",
            Version = "6.0.9800.1",
            IsExtensionPackage = true
        };

        var meta = new UpdateCatalogService.CatalogDetailMetadata(
            "AMD64", "Extension", "HP Inc.", "Audio Ext", "6.0.9800.1",
            new[] { "HDAUDIO\\FUNC_01&VEN_10EC&DEV_0245&SUBSYS_103C8C75" });

        var evaluated = UpdateCatalogService.EvaluateCandidate(device, raw, meta, "AMD64", "103C");
        Assert.Equal(DriverComparisonStatus.Incompatible, evaluated.ComparisonStatus);
        Assert.Contains("Extension", evaluated.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateCandidate_RejectsForeignLenovoSubsys17AAOnHp103CDevice()
    {
        var hpDevice = new InstalledDriver
        {
            DeviceName = "Realtek Gaming GbE Family Controller",
            DeviceClass = "Net",
            DriverVersion = "1168.18.420.2024",
            OemSubsysVendorCode = "103C",
            HardwareIds = new[]
            {
                "PCI\\VEN_10EC&DEV_8168&SUBSYS_8C75103C&REV_15",
                "PCI\\VEN_10EC&DEV_8168&SUBSYS_8C75103C",
                "PCI\\VEN_10EC&DEV_8168"
            }
        };

        var raw = new CatalogCandidate
        {
            UpdateId = "lenovo-only",
            Title = "Realtek - Net - 1168.25.0101.2026",
            Version = "1168.25.0101.2026"
        };

        // Package ONLY lists Lenovo 17AA SUBSYS IDs
        var lenovoMeta = new UpdateCatalogService.CatalogDetailMetadata(
            "AMD64", "Net", "Realtek", "Lenovo GbE", "1168.25.0101.2026",
            new[] { "PCI\\VEN_10EC&DEV_8168&SUBSYS_380117AA", "PCI\\VEN_10EC&DEV_8168&SUBSYS_380217AA" });

        var rejected = UpdateCatalogService.EvaluateCandidate(hpDevice, raw, lenovoMeta, "AMD64", "103C");
        Assert.Equal(DriverComparisonStatus.Incompatible, rejected.ComparisonStatus);
        Assert.Contains("Lenovo OEM", rejected.RejectionReason);

        // Package listing exact HP 103C SUBSYS is accepted with ExactSubsys + HP OEM badge
        var hpMeta = lenovoMeta with
        {
            HardwareIds = new[] { "PCI\\VEN_10EC&DEV_8168&SUBSYS_8C75103C" }
        };
        var accepted = UpdateCatalogService.EvaluateCandidate(hpDevice, raw, hpMeta, "AMD64", "103C");
        Assert.Equal(DriverComparisonStatus.UpdateAvailable, accepted.ComparisonStatus);
        Assert.Equal(HwidMatchTier.ExactSubsys, accepted.MatchTier);
        Assert.Equal("HP OEM", accepted.OemBadge);
    }

    [Fact]
    public void BranchAwareComparison_DistinguishesRealtek1168NetAdapterCxFrom10Ndis()
    {
        var device = new InstalledDriver
        {
            DeviceName = "Realtek Gaming GbE Family Controller",
            DeviceClass = "Net",
            DriverVersion = "1168.20.715.2024",
            DriverDate = new DateTime(2024, 7, 15),
            HardwareIds = new[] { "PCI\\VEN_10EC&DEV_8168" }
        };

        var sameBranchCandidate = UpdateCatalogService.EvaluateCandidate(
            device,
            new CatalogCandidate { UpdateId = "u1", Title = "Realtek Net 1168.22", Version = "1168.22.1105.2025", LastUpdated = new DateTime(2025, 11, 5) },
            new UpdateCatalogService.CatalogDetailMetadata("AMD64", "Net", "Realtek", "GbE", "1168.22.1105.2025", new[] { "PCI\\VEN_10EC&DEV_8168" }),
            "AMD64");

        var ndisAltBranch = UpdateCatalogService.EvaluateCandidate(
            device,
            new CatalogCandidate { UpdateId = "u2", Title = "Realtek Net 10.74", Version = "10.74.1128.2025", LastUpdated = new DateTime(2025, 11, 28) },
            new UpdateCatalogService.CatalogDetailMetadata("AMD64", "Net", "Realtek", "GbE", "10.74.1128.2025", new[] { "PCI\\VEN_10EC&DEV_8168" }),
            "AMD64");

        Assert.Equal(DriverComparisonStatus.UpdateAvailable, sameBranchCandidate.ComparisonStatus);
        Assert.Equal(DriverComparisonStatus.AltBranch, ndisAltBranch.ComparisonStatus);

        var selected = UpdateCatalogService.SelectBestCandidates(device, new[] { ndisAltBranch, sameBranchCandidate }, new[] { "PCI\\VEN_10EC&DEV_8168" });
        Assert.Equal("u1", selected.BestCandidate?.UpdateId);
        Assert.Equal("u2", selected.AlternateBranchCandidate?.UpdateId);
    }

    [Fact]
    public void DriverClassCompatibility_MapsCatalogVideoAndOtherHardwareCorrectly()
    {
        Assert.True(UpdateCatalogService.IsDriverClassCompatible("Display", "Video", "NVIDIA Display"));
        Assert.True(UpdateCatalogService.IsDriverClassCompatible("NET", "Networking", "Realtek Gaming GbE"));
        Assert.True(UpdateCatalogService.IsDriverClassCompatible("HIDClass", "OtherHardware", "Synaptics HID"));
        Assert.False(UpdateCatalogService.IsDriverClassCompatible("Display", "OtherHardware", "Generic Device"));
    }
}

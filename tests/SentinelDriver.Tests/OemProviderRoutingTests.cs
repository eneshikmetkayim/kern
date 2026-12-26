using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class OemProviderRoutingTests
{
    [Theory]
    [InlineData("HP", "HP", "OMEN by HP Gaming Laptop 17-db0xxx", "HP")]
    [InlineData("ASUSTeK COMPUTER INC.", "ASUSTeK COMPUTER INC.", "ROG STRIX B650E-F GAMING WIFI", "ASUS")]
    [InlineData("Micro-Star International Co., Ltd.", "Micro-Star International Co., Ltd.", "MAG B650 TOMAHAWK WIFI", "MSI")]
    [InlineData("Gigabyte Technology Co., Ltd.", "Gigabyte Technology Co., Ltd.", "X670E AORUS MASTER", "GIGABYTE")]
    [InlineData("ASRock", "ASRock", "B650E Taichi", "ASROCK")]
    [InlineData("LENOVO", "LENOVO", "Legion Pro 7 16IRX9H", "LENOVO")]
    [InlineData("Dell Inc.", "Dell Inc.", "XPS 15 9530", "DELL")]
    public void ResolveProvider_RoutesAllMajorOemVendorsCorrectly(
        string sysMfg, string bbMfg, string model, string expectedVendorKey)
    {
        var svc = new OemVendorService();
        var provider = svc.ResolveProvider(sysMfg, bbMfg, model);

        Assert.NotNull(provider);
        Assert.Equal(expectedVendorKey, provider!.VendorKey);
    }

    [Fact]
    public void SanitizeModelAndHpSku_CollapsesDoubleSpacesAndStripsWildcardMasks()
    {
        Assert.Equal("HP OMEN Gaming Laptop 17-db0xxx", OemVendorService.NormalizeDisplayModel("HP  OMEN   Gaming Laptop 17-db0xxx "));
        Assert.Equal("HP OMEN Gaming Laptop 17-db0", OemVendorService.SanitizeModelForSearch("HP  OMEN Gaming Laptop 17-db0xxx"));
        Assert.Equal("A44QSEA", OemVendorService.ExtractHpProductNumber("A44QSEA#AB8"));
        Assert.Equal("9Y3T2EA", OemVendorService.ExtractHpProductNumber(" 9Y3T2EA#ABA "));
    }

    [Fact]
    public async Task HpOemProvider_ProducesVerifiedCleanDriversUrlAndSkuLookupWithoutBrokenPaths()
    {
        var hpInfo = new SystemHardwareInfo
        {
            SystemManufacturer = "HP",
            SystemModel = "HP  OMEN Gaming Laptop 17-db0xxx",
            SystemSku = "A44QSEA#AB8",
            BaseBoardManufacturer = "HP",
            BaseBoardProduct = "8C75",
            BiosVersion = "F.25",
            BiosReleaseDate = "2026-01-15",
            CpuName = "AMD Ryzen 7 8845HS",
            CpuVendor = "AMD",
            Gpus = new[] { "NVIDIA GeForce RTX 4070 Laptop GPU", "AMD Radeon(TM) 780M Graphics" }
        };

        var svc = new OemVendorService();
        var res = await svc.QueryDetectedSystemAsync(hpInfo);

        Assert.Equal("HP", res.VendorName);
        Assert.Equal("HP OMEN Gaming Laptop 17-db0xxx", res.DetectedModel);
        Assert.Equal("8C75", res.SystemBoardId);
        Assert.Equal("A44QSEA#AB8", res.SystemSku);
        Assert.Equal("A44QSEA", res.CleanProductNumber);
        Assert.Equal("F.25", res.CurrentBiosVersion);

        // Verified HTTP 200 official HP drivers portal — NEVER broken /drivers/laptops?q= or /drivers/results
        Assert.Matches(@"^https://support\.hp\.com/(tr-tr|us-en)/drivers$", res.SupportPortalUrl);
        Assert.DoesNotContain("/drivers/laptops", res.SupportPortalUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/drivers/results", res.BiosPortalUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("A44QSEA", res.BiosPortalUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("17-db0xxx", res.BiosPortalUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%20%20", res.BiosPortalUrl, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(res.Drivers);

        // GPU & Chipset quick links should contain NVIDIA, AMD GPU, and AMD Chipset with verified URLs
        Assert.Contains(res.GpuChipsetLinks, l => l.Vendor == "NVIDIA" && l.Url == "https://www.nvidia.com/en-us/drivers/");
        Assert.Contains(res.GpuChipsetLinks, l => l.Vendor == "AMD" && l.Url == "https://www.amd.com/en/support/download/drivers.html");
        Assert.Contains(res.GpuChipsetLinks, l => l.Vendor == "AMD Chipset" && l.Url == "https://www.amd.com/en/support/download/drivers.html");
    }

    [Theory]
    [InlineData("ASUS", "ROG  STRIX B650E-Fxxx", "https://www.asus.com/support/download-center/")]
    [InlineData("MSI", "MAG  B650 TOMAHAWK", "https://www.msi.com/support/download")]
    [InlineData("Gigabyte", "X670E  AORUS MASTER", "https://www.gigabyte.com/Support/Consumer/Download")]
    [InlineData("ASRock", "B650E  Taichi", "https://www.asrock.com/support/index.asp?Model=B650E%20Taichi")]
    [InlineData("Lenovo", "Legion  Pro 7 16IRX9H", "https://pcsupport.lenovo.com/")]
    [InlineData("Dell", "XPS  15 9530", "https://www.dell.com/support/home/en-us?app=drivers")]
    public async Task AllSevenOemProviders_ProduceCleanVerifiedOfficialSupportUrls(
        string vendor, string messyModel, string expectedPortalUrl)
    {
        var sys = new SystemHardwareInfo
        {
            SystemManufacturer = vendor,
            BaseBoardManufacturer = vendor,
            SystemModel = messyModel,
            BaseBoardProduct = messyModel,
            CpuVendor = "Intel",
            CpuName = "Intel Core Ultra 7",
            Gpus = new[] { "Intel Arc Graphics" }
        };

        // Use offline dummy handler for ASUS/MSI API calls so unit tests stay fast & deterministic
        var svc = new OemVendorService(new HttpClient(new FailingHttpHandler()));
        var res = await svc.QueryDetectedSystemAsync(sys);

        Assert.Equal(expectedPortalUrl, res.SupportPortalUrl);
        Assert.DoesNotContain("  ", res.DetectedModel);
        Assert.DoesNotContain("%20%20", res.SupportPortalUrl);
        Assert.DoesNotContain("%20%20", res.BiosPortalUrl);
        Assert.True(Uri.TryCreate(res.SupportPortalUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https");
        Assert.Contains(res.GpuChipsetLinks, l => l.Vendor == "Intel" && l.Url.Contains("intel.com"));
        Assert.Contains(res.GpuChipsetLinks, l => l.Vendor == "Intel Chipset" && l.Url.Contains("intel.com"));
    }

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class V2ScanProvidersAndI18nTests
{
    private static readonly Regex PlaceholderRegex = new(@"\{\d+\}", RegexOptions.Compiled);

    [Fact]
    public void Localization_All22LanguagesHave100PercentKeyAndPlaceholderParity()
    {
        var loc = new LocalizationService();
        Assert.Equal(22, LocalizationService.SupportedLanguages.Count);

        var enDict = loc.LoadLanguageDictionaryReadOnly("en-US");
        Assert.True(enDict.Count >= 180, $"Expected rich key set, got {enDict.Count}");

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var dict = loc.LoadLanguageDictionaryReadOnly(lang.Code);
            Assert.Equal(enDict.Count, dict.Count);

            foreach (var (key, enVal) in enDict)
            {
                Assert.True(dict.TryGetValue(key, out var val), $"Missing key '{key}' in {lang.Code}");
                Assert.False(string.IsNullOrWhiteSpace(val), $"Empty value for '{key}' in {lang.Code}");

                var enPh = PlaceholderRegex.Matches(enVal).Select(m => m.Value).OrderBy(x => x).ToArray();
                var locPh = PlaceholderRegex.Matches(val!).Select(m => m.Value).OrderBy(x => x).ToArray();
                Assert.Equal(enPh, locPh);
            }
        }
    }

    [Theory]
    [InlineData("tr-TR", "tr-TR")]
    [InlineData("tr", "tr-TR")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("zh-Hant-HK", "zh-TW")]
    [InlineData("ar", "ar-SA")]
    [InlineData("ja", "ja-JP")]
    [InlineData("xx-UNKNOWN", "en-US")]
    public void Localization_ResolvesExactNeutralAndFallbackCultures(string input, string expected)
    {
        string resolved = LocalizationService.ResolveCultureCode(input, CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void Localization_DetectsRtlForArabicAndNotifiesOnRuntimeSwitch()
    {
        var loc = new LocalizationService();
        int changedEvents = 0;
        bool lastRtl = false;
        loc.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "Item[]") changedEvents++;
        };
        loc.LanguageChanged += (_, rtl) => lastRtl = rtl;

        loc.SetLanguage("ar-SA");
        Assert.True(loc.IsRtl);
        Assert.True(lastRtl);
        Assert.Equal("الإعدادات", loc["Nav.Settings"]);
        Assert.Equal(1, changedEvents);

        loc.SetLanguage("ja-JP");
        Assert.False(loc.IsRtl);
        Assert.False(lastRtl);
        Assert.Equal("設定", loc["Nav.Settings"]);
        Assert.Equal(2, changedEvents);

        loc.SetLanguage("tr-TR");
        Assert.False(loc.IsRtl);
        Assert.Equal("Ayarlar", loc["Nav.Settings"]);
        Assert.Equal(3, changedEvents);
    }

    [Theory]
    [InlineData("32.0.15.7283", "572.83")]
    [InlineData("32.0.16.2147", "621.47")]
    [InlineData("31.0.15.3623", "536.23")]
    [InlineData("32.0.15.6636", "566.36")]
    public void NvidiaProvider_ParsesWindowsDchDriverVersionToMarketingVersion(string winVer, string expectedMarketing)
    {
        Assert.Equal(expectedMarketing, NvidiaDriverProvider.FormatNvidiaMarketingVersion(winVer));
    }

    [Fact]
    public void NvidiaProvider_ComparesMarketingVersionsAndResolvesLaptopVsDesktop()
    {
        Assert.True(NvidiaDriverProvider.CompareNvidiaVersions("566.36", "572.83") > 0);
        Assert.Equal(0, NvidiaDriverProvider.CompareNvidiaVersions("572.83", "572.83"));
        Assert.True(NvidiaDriverProvider.CompareNvidiaVersions("621.47", "572.83") < 0);

        var laptop = NvidiaDriverProvider.ResolveNvidiaProductIds("NVIDIA GeForce RTX 4070 Laptop GPU", isNotebook: true);
        var desktop = NvidiaDriverProvider.ResolveNvidiaProductIds("NVIDIA GeForce RTX 4070", isNotebook: false);
        Assert.NotEqual(laptop.Psid, desktop.Psid);
    }

    [Theory]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", "Display", "Intel Graphics")]
    [InlineData("Intel(R) Wi-Fi 6E AX211 160MHz", "Net", "Intel Wireless Wi-Fi")]
    [InlineData("Intel(R) Wireless Bluetooth(R)", "Bluetooth", "Intel Bluetooth")]
    [InlineData("Intel(R) Ethernet Controller I226-V", "Net", "Intel Ethernet")]
    [InlineData("Intel(R) Management Engine Interface #1", "System", "Intel ME")]
    [InlineData("Intel RST VMD Controller", "SCSIAdapter", "Intel RST / VMD")]
    [InlineData("Intel(R) Serial IO I2C Host Controller", "System", "Intel Serial IO")]
    [InlineData("Intel(R) Smart Sound Technology BUS", "System", "Intel Smart Sound (SST)")]
    public void IntelProvider_ClassifiesAllExpandedPlatformFamilies(string name, string devClass, string expectedFamily)
    {
        var dev = new InstalledDriver
        {
            DeviceName = name,
            DeviceClass = devClass,
            InstanceId = "PCI\\VEN_8086&DEV_51F0"
        };
        Assert.True(IntelDriverProvider.IsIntelHardware(dev));
        Assert.Equal(expectedFamily, IntelDriverProvider.ClassifyIntelFamily(dev));
    }

    [Fact]
    public void AppSettingsService_PersistsScanNodesAndDefaultsZeroFootprint()
    {
        string path = Path.Combine(Path.GetTempPath(), $"sentinel_settings_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new AppSettingsService(path);
            var def = svc.Load();
            Assert.False(def.MinimizeToTray);
            Assert.Equal("Mica", def.BackdropMode);
            Assert.Equal("Auto", def.ScanNodeSetting);
            Assert.InRange(def.ResolveEffectiveScanNodes(), 8, 12);

            svc.Save(def with { ScanNodeSetting = "16", NvidiaBranch = "Studio", LanguageCode = "de-DE" });
            var reloaded = svc.Load();
            Assert.Equal(16, reloaded.ResolveEffectiveScanNodes());
            Assert.Equal("Studio", reloaded.NvidiaBranch);
            Assert.Equal("de-DE", reloaded.LanguageCode);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}

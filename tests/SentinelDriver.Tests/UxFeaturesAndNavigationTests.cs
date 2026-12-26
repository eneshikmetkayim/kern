using System.IO.Compression;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class UxFeaturesAndNavigationTests
{
    [Fact]
    public void CommandPaletteEngine_CoversAllPagesAndSupportsTurkishFuzzySearch()
    {
        var defaults = CommandPaletteEngine.BuildDefaultItems();

        var expectedPages = new[] { "Dashboard", "Wizard", "Updates", "Missing", "Oem", "Tuning", "Schedule", "Feedback" };
        foreach (var page in expectedPages)
        {
            Assert.Contains(defaults, i => i.ActionType == "Navigate" && i.ActionPayload == page);
        }

        // Turkish diacritic-insensitive search
        var wizardHits = CommandPaletteEngine.Filter(defaults, "hizli sihirbaz");
        Assert.NotEmpty(wizardHits);
        Assert.Equal("Wizard", wizardHits[0].ActionPayload);

        // Multi-word search
        var feedbackHits = CommandPaletteEngine.Filter(defaults, "geri bildirim");
        Assert.NotEmpty(feedbackHits);
        Assert.Equal("Feedback", feedbackHits[0].ActionPayload);

        // Toggle sidebar command
        var sidebarHits = CommandPaletteEngine.Filter(defaults, "daralt");
        Assert.Contains(sidebarHits, i => i.ActionPayload == "ToggleSidebar");
    }

    [Fact]
    public void WizardStateMachine_TransitionsStepsAndFiltersOnlyBeginnerSafeRecommendations()
    {
        var wizard = new WizardStateMachine();
        Assert.Equal(1, wizard.CurrentStep);
        Assert.False(wizard.CanGoBack);
        Assert.True(wizard.CanGoNext);

        wizard.Next();
        Assert.Equal(2, wizard.CurrentStep);
        wizard.Next();
        wizard.Next();
        Assert.Equal(4, wizard.CurrentStep);
        Assert.True(wizard.IsFinalStep);
        wizard.Next(); // clamped at 4
        Assert.Equal(4, wizard.CurrentStep);

        wizard.Back();
        Assert.Equal(3, wizard.CurrentStep);

        var catalogResults = new[]
        {
            new DriverUpdateResult
            {
                Device = new InstalledDriver { InstanceId = "DEV_AUDIO", DeviceName = "Realtek Audio", DeviceClass = "MEDIA", DriverVersion = "6.0.9500.1" },
                BestCandidate = new CatalogCandidate { Version = "6.0.9700.1", OemBadge = "HP OEM" },
                Status = DriverComparisonStatus.UpdateAvailable
            },
            new DriverUpdateResult
            {
                Device = new InstalledDriver { InstanceId = "DEV_ALT", DeviceName = "Realtek GbE", DeviceClass = "Net", DriverVersion = "1168.21.903.2024" },
                BestCandidate = new CatalogCandidate { Version = "10.74.1128.2024", OemBadge = "Universal" },
                Status = DriverComparisonStatus.AltBranch
            }
        };

        var missingDevices = new[]
        {
            new MissingDeviceItem
            {
                InstanceId = "SWD\\OVWRAPN",
                DeviceName = "Intel NPU OVWrapN",
                Reason = MissingDeviceReason.CpuVendorMismatch,
                IsSearchableInCatalog = false
            },
            new MissingDeviceItem
            {
                InstanceId = "SWD\\GENERIC",
                DeviceName = "Generic Software Component",
                Reason = MissingDeviceReason.GenericSwComponent,
                IsSearchableInCatalog = true
            },
            new MissingDeviceItem
            {
                InstanceId = "PCI\\MISSING_BT",
                DeviceName = "Unknown Bluetooth Controller",
                Reason = MissingDeviceReason.ProblemDevice,
                ReasonLabel = "Hatalı Aygıt (Kod 28)",
                IsSearchableInCatalog = true
            }
        };

        wizard.PopulateScanResults(catalogResults, missingDevices);

        Assert.True(wizard.HasCompletedScan);
        Assert.Equal(2, wizard.SafeRecommendations.Count);
        Assert.Contains(wizard.SafeRecommendations, r => r.Id == "DEV_AUDIO" && r.IsUpdateCandidate && r.FriendlyExplanation.Contains("Ses sürücüsü"));
        Assert.Contains(wizard.SafeRecommendations, r => r.Id == "PCI\\MISSING_BT" && !r.IsUpdateCandidate);
        // Expert/risky/CPU-mismatch/noise items must NOT appear in beginner wizard
        Assert.DoesNotContain(wizard.SafeRecommendations, r => r.Id == "DEV_ALT");
        Assert.DoesNotContain(wizard.SafeRecommendations, r => r.Id == "SWD\\OVWRAPN");
        Assert.DoesNotContain(wizard.SafeRecommendations, r => r.Id == "SWD\\GENERIC");
    }

    [Fact]
    public void FeedbackBundleService_SanitizesPathsAndSecretsAndCreatesValidDiagnosticZip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SentinelFeedbackTest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var svc = new FeedbackBundleService(tempDir);
            var draft = new FeedbackSubmissionDraft
            {
                Category = "Hata Bildirimi",
                UserNote = @"C:\Users\TestUser\Desktop\secret.txt dosyasinda token=SuperSecret123 hatasi oldu",
                AppVersion = "1.1.0",
                SystemInfo = new SystemHardwareInfo
                {
                    OsName = "Windows 11 Pro",
                    OsBuild = "26300",
                    SystemManufacturer = "HP",
                    SystemModel = "OMEN 17-db0xxx",
                    BaseBoardProduct = "8C75",
                    BiosVersion = "F.25",
                    CpuName = "AMD Ryzen 7 8845HS",
                    Gpus = new[] { "NVIDIA GeForce RTX 4070 Laptop GPU" }
                },
                LastErrorSummary = @"System.IO.IOException at C:\Users\TestUser\AppData\Local\test.log password=myPass99",
                RecentLogs = @"[INFO] Opened C:\Users\TestUser\file.inf api_key=abc123xyz"
            };

            string md = svc.BuildSanitizedMarkdownReport(draft);
            Assert.DoesNotContain("TestUser", md, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SuperSecret123", md);
            Assert.DoesNotContain("myPass99", md);
            Assert.DoesNotContain("abc123xyz", md);
            Assert.Contains("<USER>", md);
            Assert.Contains("<REDACTED>", md);

            string zipPath = svc.CreateDiagnosticZipBundle(draft);
            Assert.True(File.Exists(zipPath));

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var names = archive.Entries.Select(e => e.FullName).ToHashSet();
                Assert.Contains("report.json", names);
                Assert.Contains("hardware_summary.json", names);
                Assert.Contains("app.log", names);

                using var reader = new StreamReader(archive.GetEntry("app.log")!.Open());
                string logContent = reader.ReadToEnd();
                Assert.DoesNotContain("TestUser", logContent, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("abc123xyz", logContent);
            }

            string ghUrl = svc.BuildGitHubIssueUrl(draft);
            Assert.StartsWith("https://github.com/", ghUrl);
            Assert.Contains("title=", ghUrl);
            Assert.DoesNotContain("SuperSecret123", ghUrl);

            string mailto = svc.BuildMailtoUrl(draft);
            Assert.StartsWith("mailto:", mailto);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UiPreferencesService_PersistsSidebarCollapseAndBackdropMode()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"sentinel_prefs_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new UiPreferencesService(tempPath);
            var def = svc.Load();
            Assert.False(def.IsSidebarCollapsed);
            Assert.Equal("Mica", def.BackdropMode);

            svc.Save(new UiPreferences
            {
                IsSidebarCollapsed = true,
                BackdropMode = "Acrylic",
                WizardBannerDismissed = true
            });

            var reloaded = svc.Load();
            Assert.True(reloaded.IsSidebarCollapsed);
            Assert.Equal("Acrylic", reloaded.BackdropMode);
            Assert.True(reloaded.WizardBannerDismissed);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}

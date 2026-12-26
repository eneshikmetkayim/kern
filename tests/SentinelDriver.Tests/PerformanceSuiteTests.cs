using System.Buffers.Binary;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class PerformanceSuiteTests
{
    // 1. AdaptiveFrameRatePolicy Tests
    [Theory]
    [InlineData(165, 2, true, false, false, AdaptiveFrameRateMode.Adaptive, 165)]
    [InlineData(144, 2, true, false, false, AdaptiveFrameRateMode.Adaptive, 144)]
    [InlineData(240, 2, true, true, false, AdaptiveFrameRateMode.Adaptive, 120)]   // Battery caps >120Hz to 120Hz
    [InlineData(165, 2, true, true, true, AdaptiveFrameRateMode.Adaptive, 60)]     // Battery Saver caps to 60Hz
    [InlineData(165, 0, true, false, false, AdaptiveFrameRateMode.Adaptive, 60)]   // Software render tier 0 caps to 60Hz
    [InlineData(165, 2, false, false, false, AdaptiveFrameRateMode.Adaptive, 60)]  // Animations disabled caps to 60Hz
    [InlineData(240, 2, true, true, false, AdaptiveFrameRateMode.Native, 240)]     // Explicit Native mode honors monitor Hz
    [InlineData(165, 2, true, false, false, AdaptiveFrameRateMode.PowerSaver60, 60)]
    [InlineData(360, 2, true, false, false, AdaptiveFrameRateMode.Native, 240)]    // Clamped safely to MaxFps 240
    [InlineData(0, 2, true, false, false, AdaptiveFrameRateMode.Adaptive, 60)]     // Fallback 60Hz when unknown
    public void AdaptiveFrameRatePolicy_ComputesExactTargetFps(
        int monitorHz, int tier, bool anims, bool onBattery, bool saver, AdaptiveFrameRateMode mode, int expectedFps)
    {
        var decision = AdaptiveFrameRatePolicy.Evaluate(monitorHz, tier, anims, onBattery, saver, mode);
        Assert.Equal(expectedFps, decision.TargetFps);
        Assert.Equal(anims, decision.AnimationsEnabled);
    }

    // 2. DynamicSystemProfiler Tests
    [Fact]
    public void DynamicSystemProfiler_GatesBatteryHddAndNonAmdTweaksSafely()
    {
        var batteryHddIntel = DynamicSystemProfiler.BuildProfile(
            formFactor: SystemFormFactor.Laptop,
            powerSource: SystemPowerSource.Battery,
            activePowerPlanName: "Balanced",
            cpuVendor: "Intel",
            cpuName: "Intel Core i7",
            gpuTopology: GpuTopologyKind.Integrated,
            hasAmdGpu: false,
            hasNvidiaGpu: false,
            hasIntelGpu: true,
            totalRamGb: 16,
            availableRamGb: 8,
            primaryStorageClass: StorageMediaClass.Hdd,
            hasWslOrDocker: false,
            monitorHz: 60,
            renderTier: 2);

        Assert.Equal(TweakRecommendationLevel.NotRecommendedOnBattery, batteryHddIntel.Recommendations["Usb3_LpmAcOff"].Level);
        Assert.Equal(TweakRecommendationLevel.NotApplicableForHardware, batteryHddIntel.Recommendations["Amd_EnableUlps"].Level);
        Assert.Equal(TweakRecommendationLevel.NotApplicableForHardware, batteryHddIntel.Recommendations["Ssd_TrimEnabled"].Level);
        Assert.Equal(TweakRecommendationLevel.Warning, batteryHddIntel.Recommendations["Memory_StandbyPurge"].Level);

        var acNvmeAmd = DynamicSystemProfiler.BuildProfile(
            formFactor: SystemFormFactor.Laptop,
            powerSource: SystemPowerSource.AcPower,
            activePowerPlanName: "Balanced",
            cpuVendor: "AMD",
            cpuName: "AMD Ryzen 7 8845HS",
            gpuTopology: GpuTopologyKind.Hybrid,
            hasAmdGpu: true,
            hasNvidiaGpu: true,
            hasIntelGpu: false,
            totalRamGb: 32,
            availableRamGb: 18,
            primaryStorageClass: StorageMediaClass.NVMe,
            hasWslOrDocker: true,
            monitorHz: 144,
            renderTier: 2);

        Assert.Equal(TweakRecommendationLevel.Recommended, acNvmeAmd.Recommendations["Usb3_LpmAcOff"].Level);
        Assert.Equal(TweakRecommendationLevel.Recommended, acNvmeAmd.Recommendations["Ssd_TrimEnabled"].Level);
        Assert.Equal(TweakRecommendationLevel.Neutral, acNvmeAmd.Recommendations["Amd_EnableUlps"].Level);
        Assert.Contains("NVMe SSD", acNvmeAmd.ContextSummary);
        Assert.Contains("144 Hz", acNvmeAmd.ContextSummary);
        Assert.Contains("WSL/Docker", acNvmeAmd.ContextSummary);
    }

    // 3. PerformanceSnapshotService Tests (Delta Math + Pending Reboot Persistence)
    [Fact]
    public void PerformanceSnapshotService_ComputesRealDeltasAndPersistsPendingRebootSnapshot()
    {
        var before = new PerformanceSnapshot
        {
            Label = "Before",
            TimerResolutionMs = 15.625,
            TimerJitterMedianUs = 1950,
            TimerJitterP99Us = 3200,
            MsiEnabledCount = 2,
            MsiEligibleCount = 5,
            TotalRamMb = 32768,
            UsedRamMb = 12000,
            StandbyRamMb = 14000,
            FreeRamMb = 600,
            SupersededDriverCount = 4,
            SupersededDriverMb = 420.5,
            BcdAnomalyCount = 2
        };

        var after = new PerformanceSnapshot
        {
            Label = "After",
            TimerResolutionMs = 1.0,
            TimerJitterMedianUs = 1050,
            TimerJitterP99Us = 1400,
            MsiEnabledCount = 5,
            MsiEligibleCount = 5,
            TotalRamMb = 32768,
            UsedRamMb = 12000,
            StandbyRamMb = 2000,
            FreeRamMb = 12600,
            SupersededDriverCount = 0,
            SupersededDriverMb = 0,
            BcdAnomalyCount = 0
        };

        var report = PerformanceSnapshotService.Compare(before, after, isPostRebootVerified: true);
        Assert.True(report.IsPostRebootVerified);
        Assert.Contains("Yeniden Başlatma Sonrası Doğrulandı", report.SummaryText);
        Assert.True(report.Rows.Single(r => r.MetricKey == "TimerResolution").IsImproved);
        Assert.True(report.Rows.Single(r => r.MetricKey == "MsiEnabled").IsImproved);
        Assert.True(report.Rows.Single(r => r.MetricKey == "StandbyRam").IsImproved);
        Assert.True(report.Rows.Single(r => r.MetricKey == "FreeRam").IsImproved);
        Assert.True(report.Rows.Single(r => r.MetricKey == "SupersededDrivers").IsImproved);
        Assert.True(report.Rows.Single(r => r.MetricKey == "BcdAnomalies").IsImproved);

        string tempFile = Path.Combine(Path.GetTempPath(), $"kern-pending-perf-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new PerformanceSnapshotService(tempFile);
            svc.SavePendingRebootBeforeSnapshot(before);
            var loaded = svc.LoadPendingRebootBeforeSnapshot();
            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.BcdAnomalyCount);
            Assert.Equal(420.5, loaded.SupersededDriverMb);
            svc.ClearPendingRebootBeforeSnapshot();
            Assert.Null(svc.LoadPendingRebootBeforeSnapshot());
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    // 4. BcdAuditService Tests
    [Fact]
    public void BcdAuditService_DetectsCleanTscVsHarmfulTimerOverrides()
    {
        const string cleanWin11 = """
            Windows Boot Loader
            -------------------
            identifier              {current}
            device                  partition=C:
            description             Windows 11
            hypervisorlaunchtype    Auto
            nx                      OptIn
            bootmenupolicy          Standard
            """;

        var cleanReport = BcdAuditService.ParseBcdEnumOutput(cleanWin11);
        Assert.True(cleanReport.Success);
        Assert.True(cleanReport.IsHealthyNativeTsc);
        Assert.Empty(cleanReport.Findings);
        Assert.Equal("Auto", cleanReport.HypervisorLaunchType);
        Assert.Equal("OptIn", cleanReport.NxPolicy);

        const string pollutedBcd = """
            Windows Boot Loader
            -------------------
            identifier              {current}
            useplatformclock        Yes
            useplatformtick         Yes
            disabledynamictick      Yes
            tscsyncpolicy           Enhanced
            hypervisorlaunchtype    Off
            """;

        var dirtyReport = BcdAuditService.ParseBcdEnumOutput(pollutedBcd);
        Assert.True(dirtyReport.Success);
        Assert.False(dirtyReport.IsHealthyNativeTsc);
        Assert.Equal(4, dirtyReport.Findings.Count);
        Assert.Contains(dirtyReport.Findings, f => f.Key == "useplatformclock");
        Assert.Contains(dirtyReport.Findings, f => f.Key == "useplatformtick");
        Assert.Contains(dirtyReport.Findings, f => f.Key == "disabledynamictick");
        Assert.Contains(dirtyReport.Findings, f => f.Key == "tscsyncpolicy");
    }

    // 5. StorageHealthService NVMe Log Page 02h Binary Parser Tests
    [Fact]
    public void StorageHealthService_ParsesNvmeSmartLogPage02ExactOffsetsAndTbw()
    {
        var raw = new byte[512];
        raw[0] = 0x00;                                                     // CriticalWarning = 0
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(1, 2), 315);   // 315 K - 273 = 42 C
        raw[3] = 100;                                                      // AvailableSpare = 100%
        raw[4] = 10;                                                       // AvailableSpareThreshold = 10%
        raw[5] = 4;                                                        // PercentageUsed = 4% -> RemainingLife = 96%
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(32, 8), 20_000_000UL);  // 20M * 512,000 = 10.24 TB read
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(48, 8), 50_000_000UL);  // 50M * 512,000 = 25.60 TBW
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(112, 8), 180UL);        // PowerCycles
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(128, 8), 912UL);        // PowerOnHours
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(144, 8), 3UL);          // UnsafeShutdowns
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(160, 8), 0UL);          // MediaErrors

        var parsed = StorageHealthService.ParseNvmeSmartLogPage02(raw);

        Assert.Equal(0, parsed.CriticalWarning);
        Assert.Equal(42, parsed.CompositeTemperatureC);
        Assert.Equal(100, parsed.AvailableSparePercent);
        Assert.Equal(10, parsed.AvailableSpareThresholdPercent);
        Assert.Equal(4, parsed.PercentageUsed);
        Assert.Equal(96, parsed.RemainingLifePercent);
        Assert.Equal(10.24, parsed.TotalBytesReadTb);
        Assert.Equal(25.60, parsed.TotalBytesWrittenTb);
        Assert.Equal(180UL, parsed.PowerCycles);
        Assert.Equal(912UL, parsed.PowerOnHours);
        Assert.Equal(3UL, parsed.UnsafeShutdowns);
        Assert.Equal(0UL, parsed.MediaErrors);

        var (healthyWarn, _) = StorageHealthService.EvaluateDiskWarning(parsed.CriticalWarning, parsed.PercentageUsed, parsed.CompositeTemperatureC, 0);
        Assert.False(healthyWarn);

        var (hotWarn, reason) = StorageHealthService.EvaluateDiskWarning(0x01, 85, 76, 0);
        Assert.True(hotWarn);
        Assert.Contains("85", reason);
        Assert.Contains("76", reason);
    }

    // 6. MemoryOptimizationService Conditional Threshold Tests
    [Theory]
    [InlineData(32768, 512, 14000, StorageMediaClass.NVMe, true)]     // Free < 1024 MB AND Standby > 30% on NVMe -> Recommend
    [InlineData(32768, 4096, 14000, StorageMediaClass.NVMe, false)]   // Plenty of Free RAM -> Healthy, no purge needed
    [InlineData(32768, 512, 4000, StorageMediaClass.NVMe, false)]     // Standby < 30% -> Healthy
    [InlineData(16384, 400, 9000, StorageMediaClass.Hdd, false)]      // HDD-only -> NEVER recommend standby purge!
    public void MemoryOptimizationService_RecommendsPurgeOnlyWhenThresholdsMetOnSsd(
        double totalMb, double freeMb, double standbyMb, StorageMediaClass storage, bool expectedRecommend)
    {
        var (shouldRec, _) = MemoryOptimizationService.EvaluatePurgeRecommendation(totalMb, freeMb, standbyMb, storage);
        Assert.Equal(expectedRecommend, shouldRec);
    }

    // 7. DriverCleanupService Superseded Grouping, Protection & Safe Command Tests
    [Fact]
    public void DriverCleanupService_ProtectsActiveAndCriticalDriversAndNeverUsesForce()
    {
        var storePackages = new List<ThirdPartyDriverInfo>
        {
            // Display group: oem10.inf (old, inactive -> superseded) vs oem20.inf (new, active)
            new() { PublishedInfName = "oem20.inf", OriginalInfName = "nv_dispi.inf", ProviderName = "NVIDIA", DeviceClass = "Display", DriverVersion = "32.0.15.6614", EstimatedSizeBytes = 900_000_000 },
            new() { PublishedInfName = "oem10.inf", OriginalInfName = "nv_dispi.inf", ProviderName = "NVIDIA", DeviceClass = "Display", DriverVersion = "32.0.15.6094", EstimatedSizeBytes = 850_000_000 },
            // Display group: oem11.inf (old, STILL ACTIVE on secondary device -> MUST NOT be superseded!)
            new() { PublishedInfName = "oem11.inf", OriginalInfName = "nv_dispi.inf", ProviderName = "NVIDIA", DeviceClass = "Display", DriverVersion = "32.0.15.5500", EstimatedSizeBytes = 800_000_000 },
            // Storage critical group: oem3.inf (old, inactive -> flagged IsProtectedCritical=true!)
            new() { PublishedInfName = "oem4.inf", OriginalInfName = "stornvme_oem.inf", ProviderName = "WD", DeviceClass = "SCSIAdapter", DriverVersion = "2.0.0.0", EstimatedSizeBytes = 2_000_000 },
            new() { PublishedInfName = "oem3.inf", OriginalInfName = "stornvme_oem.inf", ProviderName = "WD", DeviceClass = "SCSIAdapter", DriverVersion = "1.0.0.0", EstimatedSizeBytes = 1_500_000 }
        };

        var activeInstalled = new List<InstalledDriver>
        {
            new() { DeviceName = "RTX 4070", InfName = "oem20.inf", ExtendedInfs = new[] { "oem11.inf" } },
            new() { DeviceName = "NVMe Controller", InfName = "oem4.inf" }
        };

        var superseded = DriverCleanupService.IdentifySupersededPackages(storePackages, activeInstalled);

        Assert.Equal(2, superseded.Count);
        Assert.DoesNotContain(superseded, s => s.PublishedInfName == "oem20.inf");
        Assert.DoesNotContain(superseded, s => s.PublishedInfName == "oem11.inf"); // ExtendedInf active -> protected!

        var oldNv = superseded.Single(s => s.PublishedInfName == "oem10.inf");
        Assert.False(oldNv.IsProtectedCritical);
        string safeArgs = DriverCleanupService.BuildSafeDeleteArguments(oldNv);
        Assert.Equal("/delete-driver \"oem10.inf\"", safeArgs);
        Assert.DoesNotContain("/force", safeArgs, StringComparison.OrdinalIgnoreCase);

        var oldStorage = superseded.Single(s => s.PublishedInfName == "oem3.inf");
        Assert.True(oldStorage.IsProtectedCritical);
        Assert.Throws<InvalidOperationException>(() => DriverCleanupService.BuildSafeDeleteArguments(oldStorage));
    }

    [Fact]
    public void DriverCleanupService_CleansTempCacheDirectorySafely()
    {
        string tempCache = Path.Combine(Path.GetTempPath(), $"kern-cache-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempCache, "sub"));
        File.WriteAllBytes(Path.Combine(tempCache, "driver.cab"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(tempCache, "sub", "test.inf"), new byte[1024]);

        try
        {
            var (bytesBefore, countBefore) = DriverCleanupService.InspectDirectorySize(tempCache);
            Assert.Equal(5120, bytesBefore);
            Assert.Equal(2, countBefore);

            var (ok, reclaimed, removed, _) = DriverCleanupService.CleanTemporaryCacheDirectory(tempCache);
            Assert.True(ok);
            Assert.Equal(5120, reclaimed);
            Assert.Equal(2, removed);

            var (bytesAfter, countAfter) = DriverCleanupService.InspectDirectorySize(tempCache);
            Assert.Equal(0, bytesAfter);
            Assert.Equal(0, countAfter);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, true);
        }
    }

    // 8. Locale-Independent DriverStore & Localized pnputil Parser Tests (English + Turkish + Compact)
    [Fact]
    public void DriverBackupService_ParsesLocalizedTurkishAndEnglishPnpUtilEvenWithoutBlankLines()
    {
        const string turkishNoBlankLines = """
            Microsoft PnP Yardımcı Programı
            Yayımlanan Ad:       oem10.inf
            Özgün Ad:            amdacpbus.inf
            Sağlayıcı Adı:       AMD
            Sınıf Adı:           System
            Sınıf GUID:          {4d36e97d-e325-11ce-bfc1-08002be10318}
            Sürücü Sürümü:       22.05.2024 6.0.0.91
            İmzalayan Adı:       Microsoft Windows Hardware Compatibility Publisher
            Yayımlanan Ad:       oem78.inf
            Özgün Ad:            amdacpbus.inf
            Sağlayıcı Adı:       AMD
            Sınıf Adı:           System
            Sınıf GUID:          {4d36e97d-e325-11ce-bfc1-08002be10318}
            Sürücü Sürümü:       06/17/2026 6.2620.0.0
            İmzalayan Adı:       Microsoft Windows Hardware Compatibility Publisher
            """;

        var parsed = DriverBackupService.ParsePnpUtilEnumDrivers(turkishNoBlankLines);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("oem10.inf", parsed[0].PublishedInfName);
        Assert.Equal("amdacpbus.inf", parsed[0].OriginalInfName);
        Assert.Equal("AMD", parsed[0].ProviderName);
        Assert.Equal("System", parsed[0].DeviceClass);
        Assert.Equal("6.0.0.91", parsed[0].DriverVersion);
        Assert.Equal(new DateTime(2024, 5, 22), parsed[0].DriverDate);

        Assert.Equal("oem78.inf", parsed[1].PublishedInfName);
        Assert.Equal("6.2620.0.0", parsed[1].DriverVersion);
        Assert.Equal(new DateTime(2026, 6, 17), parsed[1].DriverDate);
    }

    [Fact]
    public void DriverBackupService_ParsesDriverDatabaseVersionBinaryAndResolvesExactVersionRepoFolder()
    {
        // Real DriverDatabase 48-byte Version payload: Date = 2024-05-22 UTC, Version = 6.0.0.91
        byte[] verBytes = new byte[48];
        long ft = new DateTime(2024, 5, 22, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
        BinaryPrimitives.WriteInt64LittleEndian(verBytes.AsSpan(24, 8), ft);
        BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(32, 2), 91); // rev
        BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(34, 2), 0);  // build
        BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(36, 2), 0);  // minor
        BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(38, 2), 6);  // major

        var (ver, dt) = DriverBackupService.ParseDriverDatabaseVersionBytes(verBytes);
        Assert.Equal("6.0.0.91", ver);
        Assert.Equal(new DateTime(2024, 5, 22), dt);

        // Multi-version FileRepository folder disambiguation via DriverVer= inside INF
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kern-repo-test-{Guid.NewGuid():N}");
        string dirOld = Path.Combine(tempRoot, "atihdwt6.inf_amd64_11111111");
        string dirNew = Path.Combine(tempRoot, "atihdwt6.inf_amd64_22222222");
        Directory.CreateDirectory(dirOld);
        Directory.CreateDirectory(dirNew);
        File.WriteAllText(Path.Combine(dirOld, "atihdwt6.inf"), "[Version]\nDriverVer=05/26/2025,10.0.1.41\n");
        File.WriteAllText(Path.Combine(dirNew, "atihdwt6.inf"), "[Version]\nDriverVer=11/04/2025,10.0.1.42\n");

        try
        {
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var chosenNew = DriverBackupService.ResolveBestRepositoryFolder(new[] { dirOld, dirNew }, "atihdwt6.inf", "10.0.1.42", claimed);
            Assert.Equal(dirNew, chosenNew);
            claimed.Add(chosenNew!);

            var chosenOld = DriverBackupService.ResolveBestRepositoryFolder(new[] { dirOld, dirNew }, "atihdwt6.inf", "10.0.1.41", claimed);
            Assert.Equal(dirOld, chosenOld);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}

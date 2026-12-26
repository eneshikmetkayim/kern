using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class ArchitectureAndNotificationTests
{
    // =========================================================================
    // 1. ArchitectureAlignmentService Tests
    // =========================================================================

    [Fact]
    public void ArchitectureAlignmentService_LocksHypervisorForWslAndFlagsHpetConflict()
    {
        var profile = DynamicSystemProfiler.BuildProfile(
            SystemFormFactor.Laptop,
            SystemPowerSource.AcPower,
            "Balanced",
            "AMD",
            "AMD Ryzen 7 8845HS",
            GpuTopologyKind.Hybrid,
            hasAmdGpu: true,
            hasNvidiaGpu: true,
            hasIntelGpu: false,
            totalRamGb: 64,
            availableRamGb: 40,
            primaryStorageClass: StorageMediaClass.NVMe,
            hasWslOrDocker: true,
            monitorHz: 144,
            renderTier: 2);

        var pollutedBcd = BcdAuditService.ParseBcdEnumOutput("""
            identifier              {current}
            useplatformclock        Yes
            disabledynamictick      Yes
            hypervisorlaunchtype    Auto
            """);

        var knobs = ArchitectureAlignmentService.KernelKnobState.FromConfirmedValues(
            globalTimerResolutionRequests: 0,
            win32PrioritySeparation: 0x02,
            mmcssSystemResponsiveness: 10,
            networkThrottlingIndex: 10,
            hagsMode: 2,
            ntfsDisableDeleteNotify: 1, // TRIM disabled on NVMe -> conflict!
            ntfsDisable8dot3: 1);

        var matrix = ArchitectureAlignmentService.Evaluate(profile, pollutedBcd, knobs);

        var bcdRow = matrix.Single(m => m.KnobKey == "Bcd_ClockSource");
        Assert.Equal(ArchitectureAlignmentVerdict.ConflictsWithArchitecture, bcdRow.Verdict);

        var hvRow = matrix.Single(m => m.KnobKey == "Hypervisor_Vbs");
        Assert.Equal(ArchitectureAlignmentVerdict.LockedByPlatformDependency, hvRow.Verdict);
        Assert.True(hvRow.IsLocked);
        Assert.Contains("WSL2", hvRow.Explanation);

        var globalTimerRow = matrix.Single(m => m.KnobKey == "GlobalTimerResolutionRequests");
        Assert.Equal(ArchitectureAlignmentVerdict.RecommendedForAbTest, globalTimerRow.Verdict);

        var powerRow = matrix.Single(m => m.KnobKey == "Power_Cppc2");
        Assert.Equal(ArchitectureAlignmentVerdict.Aligned, powerRow.Verdict);

        var trimRow = matrix.Single(m => m.KnobKey == "Storage_Trim");
        Assert.Equal(ArchitectureAlignmentVerdict.ConflictsWithArchitecture, trimRow.Verdict);
    }

    // =========================================================================
    // 2. ArchitectureBenchmarkService Tests (5-Metric + A/B Classification + Persistence)
    // =========================================================================

    [Fact]
    public void ArchitectureBenchmarkService_ClassifiesImprovedWithinNoiseAndRegressedHonestly()
    {
        var baseA = new ArchitectureBenchmarkResult
        {
            Label = "Baseline A",
            PowerSource = SystemPowerSource.AcPower,
            PowerSourceLabel = "Prizde (AC)",
            QpcMedianNs = 24.0,
            QpcP99Ns = 34.0,
            TimerResolutionMs = 1.0,
            TimerJitterMedianUs = 420.0,
            TimerJitterP95Us = 520.0,
            TimerJitterP99Us = 600.0,
            DispatchMedianUs = 38.0,
            DispatchP99Us = 95.0,
            HasCounterTelemetry = true,
            DpcTimePercent = 0.8,
            InterruptTimePercent = 0.4,
            InterruptsPerSec = 14000,
            IdleOverheadCpuPercent = 0.01
        };

        // 1. WithinNoise (tiny 2ns / 10us variations -> must NOT claim fake boost!)
        var noiseB = baseA with
        {
            QpcMedianNs = 22.5,
            TimerJitterMedianUs = 410.0,
            DispatchMedianUs = 36.0
        };
        var noiseComp = ArchitectureBenchmarkService.Compare(baseA, noiseB);
        Assert.Equal(AbBenchmarkVerdict.WithinNoise, noiseComp.OverallVerdict);

        // 2. Improved (meaningful jitter & dispatch drop without efficiency regression)
        var improvedB = baseA with
        {
            TimerJitterMedianUs = 210.0,
            DispatchMedianUs = 20.0
        };
        var impComp = ArchitectureBenchmarkService.Compare(baseA, improvedB);
        Assert.Equal(AbBenchmarkVerdict.Improved, impComp.OverallVerdict);

        // 3. Regressed (HPET-style QPC regression + worse jitter + higher idle CPU)
        var regressedB = baseA with
        {
            QpcMedianNs = 420.0,
            TimerJitterMedianUs = 950.0,
            IdleOverheadCpuPercent = 2.4
        };
        var regComp = ArchitectureBenchmarkService.Compare(baseA, regressedB);
        Assert.Equal(AbBenchmarkVerdict.Regressed, regComp.OverallVerdict);

        // 4. Baseline JSON persistence across reboots
        string tempPath = Path.Combine(Path.GetTempPath(), $"kern-arch-base-{Guid.NewGuid():N}.json");
        try
        {
            var svc = new ArchitectureBenchmarkService(tempPath);
            svc.SaveBaseline(baseA);
            var loaded = svc.LoadBaseline();
            Assert.NotNull(loaded);
            Assert.Equal(24.0, loaded!.QpcMedianNs);
            Assert.Equal(420.0, loaded.TimerJitterMedianUs);
            svc.ClearBaseline();
            Assert.Null(svc.LoadBaseline());
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    // =========================================================================
    // 3. NotificationPolicyService Tests
    // =========================================================================

    [Fact]
    public void NotificationPolicyService_EnforcesMasterCategorySeverityQuietHoursAndFullscreen()
    {
        var basePrefs = new NotificationPreferences
        {
            NotificationsEnabled = true,
            InAppAlertSeverity = AlertSeverityFilter.ImportantAndCritical,
            SoundMode = NotificationSoundMode.Silent,
            NotifyDriverUpdates = true,
            NotifyMemoryPressure = false,
            QuietHoursEnabled = true,
            QuietHoursStart = "23:00",
            QuietHoursEnd = "08:00",
            SuppressInFullscreenOrGames = true
        };

        // Master disabled
        var (okMaster, rMaster) = NotificationPolicyService.ShouldDeliverToast(
            NotificationCategory.DriverUpdates, NotificationSeverity.Critical,
            basePrefs with { NotificationsEnabled = false }, new TimeOnly(14, 0), OsUserNotificationState.AcceptsNotifications);
        Assert.False(okMaster);
        Assert.Equal(NotificationSuppressReason.MasterDisabled, rMaster);

        // Category disabled
        var (okCat, rCat) = NotificationPolicyService.ShouldDeliverToast(
            NotificationCategory.MemoryPressure, NotificationSeverity.Critical,
            basePrefs, new TimeOnly(14, 0), OsUserNotificationState.AcceptsNotifications);
        Assert.False(okCat);
        Assert.Equal(NotificationSuppressReason.CategoryDisabled, rCat);

        // Severity filtered (Info blocked when ImportantAndCritical)
        var (okSev, rSev) = NotificationPolicyService.ShouldDeliverToast(
            NotificationCategory.DriverUpdates, NotificationSeverity.Info,
            basePrefs, new TimeOnly(14, 0), OsUserNotificationState.AcceptsNotifications);
        Assert.False(okSev);
        Assert.Equal(NotificationSuppressReason.SeverityFiltered, rSev);

        // Overnight Quiet Hours wrap (23:30 and 02:15 suppressed; 10:00 allowed)
        Assert.True(NotificationPolicyService.IsWithinQuietHours(new TimeOnly(23, 30), "23:00", "08:00"));
        Assert.True(NotificationPolicyService.IsWithinQuietHours(new TimeOnly(2, 15), "23:00", "08:00"));
        Assert.False(NotificationPolicyService.IsWithinQuietHours(new TimeOnly(10, 0), "23:00", "08:00"));

        // Same-day Quiet Hours (13:00 -> 15:00)
        Assert.True(NotificationPolicyService.IsWithinQuietHours(new TimeOnly(13, 45), "13:00", "15:00"));
        Assert.False(NotificationPolicyService.IsWithinQuietHours(new TimeOnly(15, 30), "13:00", "15:00"));

        var (okQuiet, rQuiet) = NotificationPolicyService.ShouldDeliverToast(
            NotificationCategory.DriverUpdates, NotificationSeverity.Critical,
            basePrefs, new TimeOnly(1, 0), OsUserNotificationState.AcceptsNotifications);
        Assert.False(okQuiet);
        Assert.Equal(NotificationSuppressReason.QuietHours, rQuiet);

        // Fullscreen D3D game auto-mute
        var (okGame, rGame) = NotificationPolicyService.ShouldDeliverToast(
            NotificationCategory.DriverUpdates, NotificationSeverity.Critical,
            basePrefs, new TimeOnly(14, 0), OsUserNotificationState.RunningD3dFullScreen);
        Assert.False(okGame);
        Assert.Equal(NotificationSuppressReason.FullscreenOrGame, rGame);

        // Allowed outside Quiet Hours + desktop active
        var (okAllow, rAllow) = NotificationPolicyService.ShouldDeliverToast(
            NotificationCategory.DriverUpdates, NotificationSeverity.Important,
            basePrefs, new TimeOnly(14, 0), OsUserNotificationState.AcceptsNotifications);
        Assert.True(okAllow);
        Assert.Equal(NotificationSuppressReason.None, rAllow);

        // Silent Toast XML generation
        string silentXml = NotificationPolicyService.BuildToastXml("KERN Alert", "Update ready", NotificationCategory.DriverUpdates, basePrefs);
        Assert.Contains("<audio silent=\"true\" />", silentXml);
        Assert.Contains("KERN Alert", silentXml);

        string soundXml = NotificationPolicyService.BuildToastXml("KERN Alert", "Update ready", NotificationCategory.DriverUpdates,
            basePrefs with { SoundMode = NotificationSoundMode.SystemDefault });
        Assert.DoesNotContain("silent=\"true\"", soundXml);
    }

    [Fact]
    public void CustomThresholds_GovernSmartRamAndDriverStoreAlerts()
    {
        var prefs = new NotificationPreferences
        {
            SmartTempWarningCelsius = 55,
            SmartWearWarningPercent = 70,
            LowFreeRamWarningMb = 2048,
            DriverStoreCleanupWarningMb = 512
        };

        var (warnTemp, _) = StorageHealthService.EvaluateDiskWarning(0, 10, 56, 0, prefs.SmartTempWarningCelsius, prefs.SmartWearWarningPercent);
        Assert.True(warnTemp);

        var (warnWear, _) = StorageHealthService.EvaluateDiskWarning(0, 72, 40, 0, prefs.SmartTempWarningCelsius, prefs.SmartWearWarningPercent);
        Assert.True(warnWear);

        var (recRam, _) = MemoryOptimizationService.EvaluatePurgeRecommendation(32768, 1500, 14000, StorageMediaClass.NVMe, prefs.LowFreeRamWarningMb);
        Assert.True(recRam);

        Assert.True(NotificationPolicyService.ShouldAlertDriverStoreCleanup(600L * 1024 * 1024, prefs));
        Assert.False(NotificationPolicyService.ShouldAlertDriverStoreCleanup(200L * 1024 * 1024, prefs));
    }

    // =========================================================================
    // 4. Zero Vanilla MessageBox.Show Regression Guard Across SentinelDriver.App
    // =========================================================================

    [Fact]
    public void SentinelDriverApp_ContainsZeroVanillaMessageBoxShowCalls()
    {
        string repoRoot = TestRepositoryPath.ResolveRepositoryRoot();
        string appSrc = TestRepositoryPath.ResolveAppProjectDirectory();

        var csFiles = Directory.EnumerateFiles(appSrc, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(csFiles);

        var offenders = new List<string>();
        foreach (var file in csFiles)
        {
            string text = File.ReadAllText(file);
            if (text.Contains("MessageBox.Show(", StringComparison.Ordinal))
                offenders.Add(Path.GetRelativePath(repoRoot, file));
        }

        Assert.Empty(offenders);
    }
}

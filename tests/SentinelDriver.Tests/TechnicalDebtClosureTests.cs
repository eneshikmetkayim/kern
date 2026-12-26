using Microsoft.Win32;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

/// <summary>
/// Deterministic regression suite closing TD-001 through TD-008 without mutating host OS state
/// or firing live Windows Toast popups.
/// </summary>
public sealed class TechnicalDebtClosureTests
{
    // =========================================================================
    // TD-001: Real Windows Toast Notifications + Explicit Balloon Fallback
    // =========================================================================

    private sealed class FakeRegistrar : IAppUserModelIdRegistrar
    {
        public int CallCount { get; private set; }
        public string? LastAumid { get; private set; }
        public (bool Ready, string? Warning) EnsureRegistered(string appUserModelId, string displayName, string? iconPath = null)
        {
            CallCount++;
            LastAumid = appUserModelId;
            return (true, null);
        }
    }

    private sealed class FakeToastTransport : IWindowsToastTransport
    {
        private readonly Exception? _exceptionToThrow;
        public int CallCount { get; private set; }
        public string? LastAumid { get; private set; }
        public string? LastXml { get; private set; }

        public FakeToastTransport(Exception? exceptionToThrow = null) => _exceptionToThrow = exceptionToThrow;

        public void ShowToastXml(string appUserModelId, string toastXml, Action<string>? onActivated = null)
        {
            CallCount++;
            LastAumid = appUserModelId;
            LastXml = toastXml;
            LastOnActivated = onActivated;
            if (_exceptionToThrow != null) throw _exceptionToThrow;
        }
        public Action<string>? LastOnActivated { get; private set; }
    }

    private sealed class FakeBalloonFallback : ITrayBalloonFallback
    {
        private readonly Exception? _exceptionToThrow;
        public int CallCount { get; private set; }
        public string? LastTitle { get; private set; }
        public string? LastMessage { get; private set; }
        public NotificationSeverity? LastSeverity { get; private set; }

        public FakeBalloonFallback(Exception? exceptionToThrow = null) => _exceptionToThrow = exceptionToThrow;

        public void ShowBalloon(string title, string message, NotificationSeverity severity)
        {
            CallCount++;
            LastTitle = title;
            LastMessage = message;
            LastSeverity = severity;
            if (_exceptionToThrow != null) throw _exceptionToThrow;
        }
    }

    [Fact]
    public void TD001_NotificationDelivery_DispatchesExactToastXmlViaWinRtPrimary()
    {
        var registrar = new FakeRegistrar();
        var toast = new FakeToastTransport();
        var balloon = new FakeBalloonFallback();
        var prefs = new NotificationPreferences { NotificationsEnabled = true, SoundMode = NotificationSoundMode.Silent };

        var svc = new NotificationDeliveryService(
            toastTransport: toast,
            aumidRegistrar: registrar,
            clock: () => new TimeOnly(14, 0),
            osStateProvider: () => OsUserNotificationState.AcceptsNotifications,
            defaultLogoPath: null);

        string expectedXml = NotificationPolicyService.BuildToastXml("KERN Update", "New GPU driver ready", NotificationCategory.DriverUpdates, prefs);
        var result = svc.Dispatch("KERN Update", "New GPU driver ready", NotificationCategory.DriverUpdates, NotificationSeverity.Important, prefs, balloon);

        Assert.Equal(NotificationDeliveryOutcome.Delivered, result.Outcome);
        Assert.Equal(NotificationDeliveryChannel.WindowsToast, result.Channel);
        Assert.Equal(NotificationSuppressReason.None, result.SuppressReason);
        Assert.True(result.IsDelivered);
        Assert.Equal(1, registrar.CallCount);
        Assert.Equal(AppBrand.AppUserModelId, registrar.LastAumid);
        Assert.Equal(1, toast.CallCount);
        Assert.Equal(expectedXml, toast.LastXml);
        Assert.Contains("<audio silent=\"true\" />", result.ToastXml);
        Assert.Equal(0, balloon.CallCount);
    }

    [Fact]
    public void TD001_NotificationDelivery_FallsBackExplicitlyToBalloonWhenToastThrows()
    {
        var registrar = new FakeRegistrar();
        var toast = new FakeToastTransport(new InvalidOperationException("WinRT Toast broker unavailable"));
        var balloon = new FakeBalloonFallback();
        var prefs = new NotificationPreferences { NotificationsEnabled = true };

        var svc = new NotificationDeliveryService(
            toastTransport: toast,
            aumidRegistrar: registrar,
            clock: () => new TimeOnly(14, 0),
            osStateProvider: () => OsUserNotificationState.AcceptsNotifications,
            defaultLogoPath: null);

        var result = svc.Dispatch("KERN Alert", "Driver check done", NotificationCategory.DriverUpdates, NotificationSeverity.Critical, prefs, balloon);

        Assert.Equal(NotificationDeliveryOutcome.DeliveredViaFallback, result.Outcome);
        Assert.Equal(NotificationDeliveryChannel.TrayBalloonFallback, result.Channel);
        Assert.True(result.IsDelivered);
        Assert.Contains("WinRT Toast broker unavailable", result.ErrorMessage);
        Assert.Equal(1, toast.CallCount);
        Assert.Equal(1, balloon.CallCount);
        Assert.Equal("KERN Alert", balloon.LastTitle);
        Assert.Equal(NotificationSeverity.Critical, balloon.LastSeverity);
    }

    [Fact]
    public void TD001_NotificationDelivery_ReturnsFailedWhenBothToastAndBalloonFail_NeverCrashes()
    {
        var registrar = new FakeRegistrar();
        var toast = new FakeToastTransport(new InvalidOperationException("Toast failed"));
        var balloon = new FakeBalloonFallback(new InvalidOperationException("NotifyIcon disposed"));
        var prefs = new NotificationPreferences { NotificationsEnabled = true };

        var svc = new NotificationDeliveryService(
            toastTransport: toast,
            aumidRegistrar: registrar,
            clock: () => new TimeOnly(14, 0),
            osStateProvider: () => OsUserNotificationState.AcceptsNotifications,
            defaultLogoPath: null);

        var result = svc.Dispatch("KERN", "Msg", NotificationCategory.DriverUpdates, NotificationSeverity.Important, prefs, balloon);

        Assert.Equal(NotificationDeliveryOutcome.Failed, result.Outcome);
        Assert.Equal(NotificationDeliveryChannel.None, result.Channel);
        Assert.False(result.IsDelivered);
        Assert.Contains("Toast failed", result.ErrorMessage);
        Assert.Contains("NotifyIcon disposed", result.ErrorMessage);
    }

    [Theory]
    [InlineData(false, true, NotificationSeverity.Critical, 14, OsUserNotificationState.AcceptsNotifications, NotificationSuppressReason.MasterDisabled)]
    [InlineData(true, false, NotificationSeverity.Critical, 14, OsUserNotificationState.AcceptsNotifications, NotificationSuppressReason.CategoryDisabled)]
    [InlineData(true, true, NotificationSeverity.Info, 14, OsUserNotificationState.AcceptsNotifications, NotificationSuppressReason.SeverityFiltered)]
    [InlineData(true, true, NotificationSeverity.Critical, 2, OsUserNotificationState.AcceptsNotifications, NotificationSuppressReason.QuietHours)]
    [InlineData(true, true, NotificationSeverity.Critical, 14, OsUserNotificationState.RunningD3dFullScreen, NotificationSuppressReason.FullscreenOrGame)]
    public void TD001_NotificationDelivery_SuppressedEventsInvokeNeitherToastNorBalloon(
        bool masterOn, bool catOn, NotificationSeverity sev, int hour, OsUserNotificationState osState, NotificationSuppressReason expectedReason)
    {
        var toast = new FakeToastTransport();
        var balloon = new FakeBalloonFallback();
        var prefs = new NotificationPreferences
        {
            NotificationsEnabled = masterOn,
            NotifyDriverUpdates = catOn,
            InAppAlertSeverity = AlertSeverityFilter.ImportantAndCritical,
            QuietHoursEnabled = true,
            QuietHoursStart = "23:00",
            QuietHoursEnd = "08:00",
            SuppressInFullscreenOrGames = true
        };

        var svc = new NotificationDeliveryService(
            toastTransport: toast,
            aumidRegistrar: new FakeRegistrar(),
            clock: () => new TimeOnly(hour, 0),
            osStateProvider: () => osState,
            defaultLogoPath: null);

        var result = svc.Dispatch("KERN", "Body", NotificationCategory.DriverUpdates, sev, prefs, balloon);

        Assert.Equal(NotificationDeliveryOutcome.Suppressed, result.Outcome);
        Assert.Equal(NotificationDeliveryChannel.None, result.Channel);
        Assert.Equal(expectedReason, result.SuppressReason);
        Assert.False(result.IsDelivered);
        Assert.Equal(0, toast.CallCount);
        Assert.Equal(0, balloon.CallCount);
    }

    // =========================================================================
    // TD-002: Complete Localization of KERN Dialogs
    // =========================================================================

    [Fact]
    public void TD002_KernDialogs_ContainZeroHardcodedTurkishAndHaveAll22LanguageKeysAndFallback()
    {
        string appRoot = TestRepositoryPath.ResolveAppProjectDirectory();
        string[] dialogFiles =
        {
            Path.Combine(appRoot, "Views", "KernDialogWindow.xaml"),
            Path.Combine(appRoot, "Views", "KernDialogWindow.xaml.cs"),
            Path.Combine(appRoot, "Services", "KernDialogService.cs")
        };

        string[] forbiddenTurkishTokens = { "\"İptal\"", "\"Tamam\"", "\"Kapsam\"", "Yönetici Yetkisi", "Şimdilik Standart" };
        foreach (var file in dialogFiles)
        {
            Assert.True(File.Exists(file), $"Expected file missing: {file}");
            string content = File.ReadAllText(file);
            foreach (var token in forbiddenTurkishTokens)
                Assert.DoesNotContain(token, content, StringComparison.Ordinal);
        }

        // Verify all 22 languages contain every Dialog.* key
        var loc = new LocalizationService();
        var enDict = loc.LoadLanguageDictionaryReadOnly("en-US");
        var dialogKeys = enDict.Keys.Where(k => k.StartsWith("Dialog.", StringComparison.Ordinal)).ToList();
        Assert.True(dialogKeys.Count >= 18, $"Expected >=18 Dialog.* keys, found {dialogKeys.Count}");

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var dict = loc.LoadLanguageDictionaryReadOnly(lang.Code);
            foreach (var key in dialogKeys)
            {
                Assert.True(dict.TryGetValue(key, out var val), $"Missing {key} in {lang.Code}");
                Assert.False(string.IsNullOrWhiteSpace(val), $"Empty {key} in {lang.Code}");
            }
        }

        // Verify base UAC dialog keys are actually translated (not English copies) in non-English locales
        foreach (var nonEn in new[] { "ar-SA", "tr-TR", "de-DE", "fr-FR", "ja-JP", "ru-RU" })
        {
            var dict = loc.LoadLanguageDictionaryReadOnly(nonEn);
            Assert.NotEqual(enDict["Dialog.UacDefaultReason"], dict["Dialog.UacDefaultReason"]);
            Assert.NotEqual(enDict["Dialog.UacCapHeader"], dict["Dialog.UacCapHeader"]);
            Assert.NotEqual(enDict["Dialog.UacCap1"], dict["Dialog.UacCap1"]);
        }

        // Missing-key lookup falls back predictably to the key name itself
        loc.SetLanguage("ar-SA");
        Assert.Equal("Dialog.NonExistentKey_Test", loc["Dialog.NonExistentKey_Test"]);
    }

    // =========================================================================
    // TD-003: Architecture Benchmark Reliability
    // =========================================================================

    [Fact]
    public void TD003_TimerWakeupMeasurement_DisclosesFallbackAndDiscardsWarmup()
    {
        int highResCalls = 0;
        int fallbackCalls = 0;

        // 1. Pure High-Resolution Waitable Timer path
        var highRes = ArchitectureBenchmarkService.MeasureTimerWakeupJitterCore(
            warmupSamples: 5,
            measuredSamples: 10,
            tryHighResWait: () => { highResCalls++; return true; },
            fallbackWait: () => { fallbackCalls++; });

        Assert.Equal(TimerMeasurementMethod.HighResolutionWaitableTimer, highRes.Method);
        Assert.False(highRes.UsedFallback);
        Assert.Equal(5, highRes.WarmupSamples);
        Assert.Equal(10, highRes.MeasuredSamples);
        Assert.Equal(15, highResCalls); // 5 warmup + 10 measured
        Assert.Equal(0, fallbackCalls);

        // 2. Pure Thread.Sleep fallback path (never silently equated to high-res!)
        highResCalls = 0;
        fallbackCalls = 0;
        var fallback = ArchitectureBenchmarkService.MeasureTimerWakeupJitterCore(
            warmupSamples: 3,
            measuredSamples: 8,
            tryHighResWait: () => { highResCalls++; return false; },
            fallbackWait: () => { fallbackCalls++; });

        Assert.Equal(TimerMeasurementMethod.ThreadSleepFallback, fallback.Method);
        Assert.True(fallback.UsedFallback);
        Assert.Equal(3, fallback.WarmupSamples);
        Assert.Equal(8, fallback.MeasuredSamples);
        Assert.Equal(11, fallbackCalls);

        // 3. Mixed fallback path (some high-res, some fallback)
        int callIdx = 0;
        var mixed = ArchitectureBenchmarkService.MeasureTimerWakeupJitterCore(
            warmupSamples: 2,
            measuredSamples: 6,
            tryHighResWait: () => (++callIdx) % 2 == 0,
            fallbackWait: () => { });

        Assert.Equal(TimerMeasurementMethod.MixedFallback, mixed.Method);
        Assert.True(mixed.UsedFallback);
    }

    [Fact]
    public void TD003_DpcTelemetry_RepresentsUnavailableAsNullNeverFakeZero_AndAggregatesMultiSample()
    {
        // Unavailable counters -> null (NEVER 0.00%!)
        var unavailable = ArchitectureBenchmarkService.SampleDpcAndInterruptTelemetry(
            sampleCount: 4,
            sampleIntervalMs: 0,
            readSingleSample: () => (false, 0, 0, 0));

        Assert.False(unavailable.HasCounterTelemetry);
        Assert.Equal(0, unavailable.SampleCount);
        Assert.Null(unavailable.DpcMedianPercent);
        Assert.Null(unavailable.DpcMaxPercent);
        Assert.Null(unavailable.InterruptMedianPercent);
        Assert.Null(unavailable.InterruptsPerSecMedian);

        // Multi-sample median + max aggregation
        var samples = new (bool, double, double, double)[]
        {
            (true, 0.5, 0.2, 10000),
            (true, 1.5, 0.8, 16000),
            (true, 1.0, 0.4, 12000),
            (true, 3.0, 1.2, 20000),
            (true, 0.8, 0.3, 11000)
        };
        int idx = 0;
        var sampled = ArchitectureBenchmarkService.SampleDpcAndInterruptTelemetry(
            sampleCount: samples.Length,
            sampleIntervalMs: 0,
            readSingleSample: () => samples[idx++]);

        Assert.True(sampled.HasCounterTelemetry);
        Assert.Equal(5, sampled.SampleCount);
        Assert.Equal(1.0, sampled.DpcMedianPercent);
        Assert.Equal(3.0, sampled.DpcMaxPercent);
        Assert.Equal(0.4, sampled.InterruptMedianPercent);
        Assert.Equal(1.2, sampled.InterruptMaxPercent);
        Assert.Equal(12000, sampled.InterruptsPerSecMedian);

        // Compare with unavailable DPC and mismatched timer method -> honest disclosure, no fake zero or fake boost
        var loc = LocalizationService.Instance;
        loc.SetLanguage("en-US");
        var a = new ArchitectureBenchmarkResult
        {
            QpcMedianNs = 24, QpcP99Ns = 35,
            TimerMeasurementMethod = TimerMeasurementMethod.HighResolutionWaitableTimer, UsedTimerFallback = false,
            TimerJitterMedianUs = 400, TimerJitterP99Us = 600,
            DispatchMedianUs = 30, DispatchP99Us = 80,
            HasCounterTelemetry = false, DpcTimePercent = null, InterruptTimePercent = null,
            AppProcessCpuOverheadPercent = 0.02
        };
        var b = a with
        {
            TimerMeasurementMethod = TimerMeasurementMethod.ThreadSleepFallback, UsedTimerFallback = true,
            TimerJitterMedianUs = 50 // must NOT count as Improved due to method mismatch!
        };

        var comp = ArchitectureBenchmarkService.Compare(a, b);
        var timerRow = comp.Rows.Single(r => r.MetricKey == "TimerJitter");
        Assert.Equal(AbBenchmarkVerdict.WithinNoise, timerRow.Verdict);
        Assert.Contains("mismatch", timerRow.DeltaText, StringComparison.OrdinalIgnoreCase);

        var dpcRow = comp.Rows.Single(r => r.MetricKey == "DpcInterrupt");
        Assert.Equal("Unavailable", dpcRow.BaselineText);
        Assert.Equal("Unavailable", dpcRow.CandidateText);

        var cpuRow = comp.Rows.Single(r => r.MetricKey == "AppProcessCpuOverhead");
        Assert.Contains("Application Process CPU", cpuRow.MetricLabel, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // TD-004 & TD-005: Evidence-Based Recommendations + Hardened Registry/System Detection
    // =========================================================================

    private sealed class FakeRegistryStateReader : IRegistryStateReader
    {
        private readonly Dictionary<string, RegistryReadResult<int>> _dwords = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RegistryReadResult<string>> _strings = new(StringComparer.OrdinalIgnoreCase);

        public void SetDword(RegistryHive hive, string path, string name, RegistryReadResult<int> result)
            => _dwords[$"{hive}|{path}|{name}"] = result;

        public void SetString(RegistryHive hive, string path, string name, RegistryReadResult<string> result)
            => _strings[$"{hive}|{path}|{name}"] = result;

        public RegistryReadResult<int> ReadDword(RegistryHive hive, string subKeyPath, string valueName)
            => _dwords.TryGetValue($"{hive}|{subKeyPath}|{valueName}", out var r) ? r : RegistryReadResult<int>.Missing();

        public RegistryReadResult<string> ReadString(RegistryHive hive, string subKeyPath, string valueName)
            => _strings.TryGetValue($"{hive}|{subKeyPath}|{valueName}", out var r) ? r : RegistryReadResult<string>.Missing();

        public RegistryReadResult<bool> SubKeyExists(RegistryHive hive, string subKeyPath)
            => RegistryReadResult<bool>.Missing();
    }

    [Fact]
    public void TD004_TD005_RegistryReadResult_DistinguishesPresentZeroFromMissingAndErrors_AndNeverEmitsFalseRecommendations()
    {
        var profile = DynamicSystemProfiler.BuildProfile(
            SystemFormFactor.Laptop, SystemPowerSource.AcPower,
            activePowerPlanName: "", // unconfirmed power plan!
            cpuVendor: "AMD", cpuName: "AMD Ryzen 7 8845HS",
            gpuTopology: GpuTopologyKind.Hybrid, hasAmdGpu: true, hasNvidiaGpu: true, hasIntelGpu: false,
            totalRamGb: 32, availableRamGb: 16,
            primaryStorageClass: StorageMediaClass.Unknown, // unconfirmed storage class!
            hasWslOrDocker: false, monitorHz: 144, renderTier: 2);

        var unconfirmedBcd = new BcdAuditReport
        {
            Success = false,
            RequiresElevation = true,
            ProbeStatus = SystemProbeStatus.ElevationRequired
        };

        var knobs = new ArchitectureAlignmentService.KernelKnobState(
            GlobalTimerResolutionRequests: RegistryReadResult<int>.AccessDenied("Denied"),
            Win32PrioritySeparation: RegistryReadResult<int>.InvalidType(RegistryValueKind.String, "Wrong type"),
            MmcssSystemResponsiveness: RegistryReadResult<int>.ReadError("IO failure"),
            NetworkThrottlingIndex: RegistryReadResult<int>.Missing(),
            HagsMode: RegistryReadResult<int>.Present(0, RegistryValueKind.DWord), // explicit 0!
            NtfsDisableDeleteNotify: RegistryReadResult<int>.Missing(),            // missing -> OS default!
            NtfsDisable8dot3: RegistryReadResult<int>.Present(1, RegistryValueKind.DWord));

        var matrix = ArchitectureAlignmentService.Evaluate(profile, unconfirmedBcd, knobs);

        // Every unreadable / unconfirmed item MUST emit InformationalInconclusive — NEVER false Aligned or Conflict!
        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "Bcd_ClockSource").Verdict);
        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "Hypervisor_Vbs").Verdict);
        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "GlobalTimerResolutionRequests").Verdict);
        Assert.Equal(RegistryReadState.AccessDenied, matrix.Single(m => m.KnobKey == "GlobalTimerResolutionRequests").RegistryState);

        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "Win32PrioritySeparation").Verdict);
        Assert.Equal(RegistryReadState.InvalidType, matrix.Single(m => m.KnobKey == "Win32PrioritySeparation").RegistryState);

        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "Mmcss_Responsiveness").Verdict);
        Assert.Equal(RegistryReadState.ReadError, matrix.Single(m => m.KnobKey == "Mmcss_Responsiveness").RegistryState);

        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "Power_Cppc2").Verdict);
        Assert.Equal(ArchitectureAlignmentVerdict.InformationalInconclusive, matrix.Single(m => m.KnobKey == "Storage_Trim").Verdict);

        // Explicit Present(0) on HAGS vs Missing on TRIM must be clearly distinguished in DetectedState
        var hagsItem = matrix.Single(m => m.KnobKey == "Wddm_Hags");
        Assert.Contains("Explicitly set: 0", hagsItem.DetectedState);
        Assert.Equal(RegistryReadState.Present, hagsItem.RegistryState);

        var trimItem = matrix.Single(m => m.KnobKey == "Storage_Trim");
        Assert.Contains("Missing", trimItem.DetectedState);
        Assert.Equal(RegistryReadState.Missing, trimItem.RegistryState);

        // Fact vs OS Default vs Recommendation + Applicability + Trade-offs separated on EVERY row
        foreach (var item in matrix)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.DetectedState));
            Assert.False(string.IsNullOrWhiteSpace(item.OsDefault));
            Assert.False(string.IsNullOrWhiteSpace(item.Recommendation));
            Assert.False(string.IsNullOrWhiteSpace(item.ApplicabilityConditions));
            Assert.False(string.IsNullOrWhiteSpace(item.TradeOffs));
            Assert.DoesNotContain("NAND ömrü hızla kısalır", item.Explanation, StringComparison.OrdinalIgnoreCase);
        }

        // Verify accurate TRIM explanation on confirmed NVMe SSD (no categorical NAND lifespan claims!)
        var ssdProfile = profile with { PrimaryStorageClass = StorageMediaClass.NVMe, ActivePowerPlanName = "Balanced" };
        var ssdMatrix = ArchitectureAlignmentService.Evaluate(ssdProfile, unconfirmedBcd, knobs);
        var ssdTrim = ssdMatrix.Single(m => m.KnobKey == "Storage_Trim");
        Assert.Contains("garbage collection", ssdTrim.Recommendation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("over-provisioning", ssdTrim.Recommendation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NAND lifespan", ssdTrim.Recommendation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TD005_InputLagTuningService_AndBcdAudit_PreserveUncertaintyWithoutCoercion()
    {
        var fake = new FakeRegistryStateReader();
        fake.SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
            "SystemResponsiveness", RegistryReadResult<int>.AccessDenied("No access"));
        fake.SetDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
            "HwSchMode", RegistryReadResult<int>.InvalidType(RegistryValueKind.String, "Not DWORD"));
        fake.SetDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\PriorityControl",
            "Win32PrioritySeparation", RegistryReadResult<int>.ReadError("Corrupt hive"));
        fake.SetDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem",
            "NtfsDisableDeleteNotify", RegistryReadResult<int>.Present(0, RegistryValueKind.DWord));
        // Leave NtfsDisable8dot3NameCreation Missing

        var settings = InputLagTuningService.ReadRegistrySettings(fake);

        var mmcss = settings.Single(s => s.Key == "MMCSS_SystemResponsiveness");
        Assert.Equal(RegistryReadState.AccessDenied, mmcss.RegistryState);
        Assert.False(mmcss.CanToggle);
        Assert.False(mmcss.IsOptimal);

        var hags = settings.Single(s => s.Key == "Windows_HAGS");
        Assert.Equal(RegistryReadState.InvalidType, hags.RegistryState);
        Assert.False(hags.CanToggle);

        var prio = settings.Single(s => s.Key == "Win32PrioritySeparation");
        Assert.Equal(RegistryReadState.ReadError, prio.RegistryState);
        Assert.False(prio.CanToggle);

        var trim = settings.Single(s => s.Key == "Ssd_TrimEnabled");
        Assert.Equal(RegistryReadState.Present, trim.RegistryState);
        Assert.True(trim.IsOptimal);

        var n83 = settings.Single(s => s.Key == "Ntfs_Disable8dot3");
        Assert.Equal(RegistryReadState.Missing, n83.RegistryState);
        Assert.Contains("OS Default", n83.CurrentValue);

        // BcdAuditService parse error on empty/garbage output
        var parseErr = BcdAuditService.ParseBcdEnumOutput("   ");
        Assert.False(parseErr.Success);
        Assert.Equal(SystemProbeStatus.ParseError, parseErr.ProbeStatus);
    }

    // =========================================================================
    // TD-007: Driver Backup Integrity & Restore Safety Regression Tests
    // =========================================================================

    [Fact]
    public async Task TD007_BackupIntegrity_CatchesCorruptionMissingMalformedIncompleteAndPreservesBackupOnFailure()
    {
        string root = Path.Combine(Path.GetTempPath(), "kern_td007_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            // Helper to build a valid v2 atomic backup snapshot with 2 payload files (.inf + .sys)
            async Task<(string SnapDir, string InfPath, string SysPath, DriverBackupManifest Manifest)> CreateValidSnapshotAsync(string name)
            {
                string snapDir = Path.Combine(root, name);
                string subDir = Path.Combine(snapDir, "oem14_nv");
                Directory.CreateDirectory(subDir);
                string infPath = Path.Combine(subDir, "nv_dispi.inf");
                string sysPath = Path.Combine(subDir, "nvlddmkm.sys");
                await File.WriteAllTextAsync(infPath, "[Version]\nSignature=\"$WINDOWS NT$\"\n");
                await File.WriteAllBytesAsync(sysPath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

                var payloadFiles = DriverBackupService.BuildPayloadFileChecksums(snapDir, subDir);
                var manifest = new DriverBackupManifest
                {
                    SchemaVersion = 2,
                    SnapshotId = name,
                    Label = name,
                    CompletedUtc = DateTimeOffset.UtcNow,
                    IsComplete = true,
                    DriverCount = 1,
                    TotalBytes = payloadFiles.Sum(f => f.SizeBytes),
                    Entries = new[]
                    {
                        new DriverBackupManifestEntry
                        {
                            PublishedInfName = "oem14.inf",
                            OriginalInfName = "nv_dispi.inf",
                            Subfolder = "oem14_nv",
                            InfRelativePath = Path.Combine("oem14_nv", "nv_dispi.inf"),
                            DeviceName = "NVIDIA RTX 4070",
                            ProviderName = "NVIDIA",
                            DriverVersion = "32.0.16.2147",
                            InfSha256 = DriverBackupService.ComputeFileSha256(infPath),
                            SizeBytes = payloadFiles.Sum(f => f.SizeBytes),
                            PayloadFiles = payloadFiles
                        }
                    }
                };
                await DriverBackupService.WriteManifestAsync(Path.Combine(snapDir, DriverBackupService.ManifestFileName), manifest);
                return (snapDir, infPath, sysPath, manifest);
            }

            // 1. Valid backup passes full integrity validation
            var (validDir, _, _, _) = await CreateValidSnapshotAsync("valid_snap");
            var validReport = DriverBackupService.ValidateBackupIntegrity(validDir);
            Assert.True(validReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.None, validReport.PrimaryFailure);
            Assert.Equal(2, validReport.VerifiedFiles);

            // 2. Corrupted payload (same length, flipped byte -> SHA-256 mismatch)
            var (corruptDir, _, corruptSys, corruptManifest) = await CreateValidSnapshotAsync("corrupt_sha");
            await File.WriteAllBytesAsync(corruptSys, new byte[] { 9, 2, 3, 4, 5, 6, 7, 8 });
            var corruptReport = DriverBackupService.ValidateBackupIntegrity(corruptDir);
            Assert.False(corruptReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.HashMismatch, corruptReport.PrimaryFailure);
            Assert.Equal(1, corruptReport.HashMismatchFiles);

            // Failed restore aborts BEFORE pnputil and preserves ALL existing backup files intact!
            var backupSvc = new DriverBackupService();
            var restoreRes = await backupSvc.RestoreDriverEntryAsync(corruptDir, corruptManifest.Entries[0]);
            Assert.False(restoreRes.Success);
            Assert.Equal(BackupIntegrityFailureKind.HashMismatch, restoreRes.IntegrityFailure);
            Assert.True(File.Exists(corruptSys));
            Assert.True(File.Exists(Path.Combine(corruptDir, DriverBackupService.ManifestFileName)));

            // 3. Size mismatch
            var (sizeDir, _, sizeSys, _) = await CreateValidSnapshotAsync("corrupt_size");
            await File.WriteAllBytesAsync(sizeSys, new byte[] { 1, 2, 3 });
            var sizeReport = DriverBackupService.ValidateBackupIntegrity(sizeDir);
            Assert.False(sizeReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.SizeMismatch, sizeReport.PrimaryFailure);

            // 4. Missing manifest
            string noManifestDir = Path.Combine(root, "no_manifest");
            Directory.CreateDirectory(noManifestDir);
            var noManifestReport = DriverBackupService.ValidateBackupIntegrity(noManifestDir);
            Assert.False(noManifestReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.MissingManifest, noManifestReport.PrimaryFailure);

            // 5. Malformed JSON manifest
            string badJsonDir = Path.Combine(root, "bad_json");
            Directory.CreateDirectory(badJsonDir);
            await File.WriteAllTextAsync(Path.Combine(badJsonDir, DriverBackupService.ManifestFileName), "{ invalid json");
            var badJsonReport = DriverBackupService.ValidateBackupIntegrity(badJsonDir);
            Assert.False(badJsonReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.MalformedManifest, badJsonReport.PrimaryFailure);

            // 6. Missing payload file
            var (missingFileDir, _, missingSys, _) = await CreateValidSnapshotAsync("missing_payload");
            File.Delete(missingSys);
            var missingFileReport = DriverBackupService.ValidateBackupIntegrity(missingFileDir);
            Assert.False(missingFileReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.MissingPayloadFile, missingFileReport.PrimaryFailure);

            // 7. Incomplete backup directory (.backup-in-progress marker OR missing .backup-complete marker)
            var (inProgDir, _, _, _) = await CreateValidSnapshotAsync("incomplete_inprog");
            await File.WriteAllTextAsync(Path.Combine(inProgDir, DriverBackupService.InProgressMarkerFileName), "started");
            var inProgReport = DriverBackupService.ValidateBackupIntegrity(inProgDir);
            Assert.False(inProgReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.IncompleteBackup, inProgReport.PrimaryFailure);

            var (noMarkerDir, _, _, _) = await CreateValidSnapshotAsync("incomplete_nomarker");
            File.Delete(Path.Combine(noMarkerDir, DriverBackupService.CompleteMarkerFileName));
            var noMarkerReport = DriverBackupService.ValidateBackupIntegrity(noMarkerDir);
            Assert.False(noMarkerReport.IsValid);
            Assert.Equal(BackupIntegrityFailureKind.IncompleteBackup, noMarkerReport.PrimaryFailure);

            // 8. Destructive post-update cleanup gate: strictly requires BOTH install success AND valid backup integrity
            var (okBoth, _) = DriverCleanupService.CanExecutePostUpdateCleanup(
                new DriverInstallResult { Success = true }, validReport);
            Assert.True(okBoth);

            var (failInstall, _) = DriverCleanupService.CanExecutePostUpdateCleanup(
                new DriverInstallResult { Success = false }, validReport);
            Assert.False(failInstall);

            var (failBackup, _) = DriverCleanupService.CanExecutePostUpdateCleanup(
                new DriverInstallResult { Success = true }, corruptReport);
            Assert.False(failBackup);

            var (nullBackup, _) = DriverCleanupService.CanExecutePostUpdateCleanup(
                new DriverInstallResult { Success = true }, null);
            Assert.False(nullBackup);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // TD-008: Fluent UX Token Centralization & Accessibility Regression Guard
    // =========================================================================

    [Fact]
    public void TD008_ViewsAndDialog_UseCentralizedTokensAndKeyboardAccessibility()
    {
        string appRoot = TestRepositoryPath.ResolveAppProjectDirectory();
        string viewsDir = Path.Combine(appRoot, "Views");
        Assert.True(Directory.Exists(viewsDir), $"Expected Views directory missing: {viewsDir}");

        var viewFiles = Directory.EnumerateFiles(viewsDir, "*.xaml").ToList();
        Assert.NotEmpty(viewFiles);

        foreach (var xaml in viewFiles)
        {
            string text = File.ReadAllText(xaml);
            Assert.DoesNotContain("#F59E0B", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#EF4444", text, StringComparison.OrdinalIgnoreCase);
        }

        string dlgCs = File.ReadAllText(Path.Combine(viewsDir, "KernDialogWindow.xaml.cs"));
        Assert.DoesNotContain("Color.FromRgb(", dlgCs, StringComparison.Ordinal);

        string dlgXaml = File.ReadAllText(Path.Combine(viewsDir, "KernDialogWindow.xaml"));
        Assert.Contains("IsDefault=\"True\"", dlgXaml);
        Assert.Contains("IsCancel=\"True\"", dlgXaml);
        Assert.Contains("AutomationProperties.Name", dlgXaml);
        Assert.Contains("TabIndex=", dlgXaml);
    }
}

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentinelDriver.App.Services;
using SentinelDriver.Core;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly HardwareInventoryService _inventory;
    private readonly UpdateCatalogService _catalog;
    private readonly UnifiedDriverScanService _unifiedScan;
    private readonly CabVerificationService _cabVerifier;
    private readonly DriverInstallerService _installer;
    private readonly RegistryBackupService _registryBackup;
    private readonly OemVendorService _oem;
    private readonly MsiModeService _msi;
    private readonly InputLagTuningService _inputLag;
    private readonly SchedulerService _scheduler;
    private readonly TrayService _tray;
    private readonly DiagnosticLogger _logger;
    private readonly FeedbackBundleService _feedback;
    private readonly AppSettingsService _settingsService;
    private readonly DriverBackupService _driverBackup;
    private readonly LiveConsoleLogger _consoleLogger;
    private readonly BackgroundOperationQueue _operationQueue;
    private readonly DeviceRemediationService _remediation = new();
    private readonly WizardStateMachine _wizard = new();
    private readonly ElevationRelaunchService _elevationRelaunch = ElevationRelaunchService.Default;

    private readonly List<DriverUpdateRowViewModel> _allUpdateRows = new();
    private readonly List<MsiDeviceRowViewModel> _allMsiRows = new();
    private readonly List<MissingDeviceItem> _allMissingDevices = new();
    private readonly HashSet<string> _ignoredDeviceIds = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<InstalledDriver> _allInstalledDrivers = Array.Empty<InstalledDriver>();
    private string? _localOemSubsysVendor;
    private bool _driversLoaded;
    private bool _oemLoaded;
    private bool _tuningLoaded;
    private bool _scheduleLoaded;
    private bool _scheduleIsRegistered;
    private string _scheduleRegisteredSummary = string.Empty;
    private bool _isLoadingSettings;

    public event Action<bool>? MinimizeToTrayChanged;
    public event Action<string>? NavigationRequested;
    public event Action<string>? BackdropModeChanged;
    public event Action<string>? ThemeModeChanged;
    public event Action<string>? AnimationModeChanged;
    public event Action<int>? WizardStepDirectionChanged; // +1 forward, -1 back
    public event Action? WindowRestoreRequested;

    // Shell & Appearance State
    [ObservableProperty] private string _activePageKey = "Dashboard";
    [ObservableProperty] private string _activePageTitle = LocalizationService.Instance["Nav.Home"];
    [ObservableProperty] private bool _isSidebarCollapsed;
    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandPaletteQuery = string.Empty;
    [ObservableProperty] private CommandPaletteItem? _selectedPaletteItem;
    [ObservableProperty] private string _selectedLanguageCode = "auto";

    public ObservableCollection<CommandPaletteItem> FilteredPaletteItems { get; } = new();
    [ObservableProperty] private string _themeMode = "System";
    [ObservableProperty] private string _backdropMode = "Mica";
    [ObservableProperty] private string _animationMode = "System";
    [ObservableProperty] private FlowDirection _appFlowDirection = FlowDirection.LeftToRight;

    // Scan Engine Settings
    [ObservableProperty] private string _scanNodeSetting = "Auto";
    [ObservableProperty] private bool _enableNvidiaSource = true;
    [ObservableProperty] private bool _enableAmdSource = true;
    [ObservableProperty] private bool _enableIntelSource = true;
    [ObservableProperty] private bool _enableCatalogSource = true;
    [ObservableProperty] private bool _enableOemSource = true;
    [ObservableProperty] private string _nvidiaBranch = "GameReady";
    [ObservableProperty] private bool _enableIdleWorkingSetTrim = true;

    // Busy / Progress / Status
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = LocalizationService.Instance["Status.Ready"];
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMax = 100;
    [ObservableProperty] private string _progressText = string.Empty;

    // Admin / Reboot / Error Banners
    [ObservableProperty] private bool _isElevated;
    [ObservableProperty] private bool _rebootRequired;
    [ObservableProperty] private string _rebootMessage = string.Empty;
    [ObservableProperty] private bool _hasErrorBanner;
    [ObservableProperty] private string _errorBannerTitle = string.Empty;
    [ObservableProperty] private string _errorBannerMessage = string.Empty;

    // Dashboard & Hardware
    [ObservableProperty] private SystemHardwareInfo _systemInfo = new();
    [ObservableProperty] private TimerResolutionInfo _timerResolution = new();
    [ObservableProperty] private int _totalDriversCount;
    [ObservableProperty] private int _updatesAvailableCount;
    [ObservableProperty] private int _missingDevicesCount;
    [ObservableProperty] private int _msiSafeCount;
    [ObservableProperty] private int _extendedInfsCount;
    [ObservableProperty] private string _gpuSummaryText = "-";

    // Formatted Home localized descriptions (auto-updated on count/language changes)
    [ObservableProperty] private string _homeDriversDescription = string.Empty;
    [ObservableProperty] private string _homeMissingDescription = string.Empty;
    [ObservableProperty] private string _homeTuningDescription = string.Empty;
    [ObservableProperty] private string _homeScheduleDescription = string.Empty;

    // Page 2: Update Catalog filters
    [ObservableProperty] private string _selectedUpdateStatusKey = "All";
    [ObservableProperty] private DriverHardwareCategory _selectedUpdateCategory = DriverHardwareCategory.All;
    [ObservableProperty] private string _updateSearchQuery = string.Empty;

    // Page 3: Missing / Compatibility Remediation
    [ObservableProperty] private bool _showIgnoredMissingDevices;
    [ObservableProperty] private int _ignoredMissingDevicesCount;
    [ObservableProperty] private string _showIgnoredButtonText = string.Empty;

    // Page 4: OEM Hub
    [ObservableProperty] private OemVendorResult _oemResult = new();
    [ObservableProperty] private string _customOemVendor = "ASUS";
    [ObservableProperty] private string _customOemModel = "ROG STRIX B650E-F GAMING WIFI";

    // Page 5: MSI Mode & Input Lag
    [ObservableProperty] private bool _isTuningMsiTab = true;
    [ObservableProperty] private bool _isTuningInputLagTab;
    [ObservableProperty] private string _msiSearchQuery = string.Empty;
    [ObservableProperty] private bool _unlockHighRiskUsb;
    [ObservableProperty] private InputLagSnapshot _inputLagSnapshot = new();
    [ObservableProperty] private PowerPlanInfo? _selectedPowerPlan;

    // Page 6: Scheduler & Backups
    [ObservableProperty] private ScheduleInterval _selectedScheduleInterval = ScheduleInterval.Disabled;
    [ObservableProperty] private string _scheduleTimeOfDay = "10:00";
    [ObservableProperty] private bool _scheduleShowNotifications = true;
    [ObservableProperty] private bool _minimizeToTray = false;
    [ObservableProperty] private string _scheduleStatusText = LocalizationService.Instance["Schedule.NotRegistered"];
    [ObservableProperty] private LastCheckSummary? _lastCheckSummary;

    // Guided Wizard (4-Step Beginner Mode + Optional Performance-Aware Mode)
    [ObservableProperty] private int _wizardCurrentStep = 1;
    [ObservableProperty] private string _wizardStepTitle = LocalizationService.Instance["Wizard.Step1Title"];
    [ObservableProperty] private bool _wizardHasScanned;
    [ObservableProperty] private bool _wizardEnableWeeklySchedule = true;
    [ObservableProperty] private bool _wizardIncludePerformanceTweaks;
    [ObservableProperty] private string _wizardScanSummaryText = LocalizationService.Instance["Wizard.ScanDefaultDesc"];

    // Feedback / Error Report Page
    [ObservableProperty] private string _feedbackCategory = "Bug";
    [ObservableProperty] private string _feedbackUserNote = string.Empty;
    [ObservableProperty] private string _feedbackPreviewText = string.Empty;
    [ObservableProperty] private string _feedbackActionStatus = string.Empty;

    public string RuntimeInfoText => $".NET {Environment.Version} · {SentinelPaths.BaseDataDir}";

    public ObservableCollection<DriverUpdateRowViewModel> FilteredUpdateRows { get; } = new();
    public ObservableCollection<MissingDeviceItem> MissingDevices { get; } = new();
    public ObservableCollection<OemDriverEntry> OemDrivers { get; } = new();
    public ObservableCollection<GpuChipsetPortalLink> GpuChipsetLinks { get; } = new();
    public ObservableCollection<MsiDeviceRowViewModel> FilteredMsiDevices { get; } = new();
    public ObservableCollection<InputLagSetting> InputLagSettings { get; } = new();
    public ObservableCollection<NetworkAdapterLatencyInfo> NetworkAdapters { get; } = new();
    public ObservableCollection<PowerPlanInfo> PowerPlans { get; } = new();
    public ObservableCollection<BackupSnapshot> BackupHistory { get; } = new();
    public ObservableCollection<WizardRecommendationRowViewModel> WizardRecommendations { get; } = new();
    public ObservableCollection<WizardPerformanceOptionRowViewModel> WizardPerformanceOptions { get; } = new();

    public ObservableCollection<NamedOption> LanguageChoices { get; } = new();
    public ObservableCollection<NamedOption> ThemeChoices { get; } = new();
    public ObservableCollection<NamedOption> AnimationChoices { get; } = new();
    public ObservableCollection<NamedOption> ScanNodeChoices { get; } = new();
    public ObservableCollection<NamedOption> NvidiaBranchChoices { get; } = new();
    public ObservableCollection<NamedOption> UpdateStatusFilterChoices { get; } = new();
    public ObservableCollection<NamedOption> FeedbackCategoryChoices { get; } = new();

    public IReadOnlyList<string> BackdropModeOptions { get; } = new[] { "Mica", "MicaAlt", "Acrylic" };
    public IReadOnlyList<string> CustomOemVendors { get; } = new[] { "ASUS", "MSI", "HP", "Lenovo", "Gigabyte", "ASRock", "Dell" };
    public IReadOnlyList<MsiDevicePriority> PriorityOptions { get; } = new[]
    {
        MsiDevicePriority.Undefined, MsiDevicePriority.Low, MsiDevicePriority.Normal, MsiDevicePriority.High
    };
    public IReadOnlyList<ScheduleInterval> ScheduleIntervalOptions { get; } = new[]
    {
        ScheduleInterval.Disabled, ScheduleInterval.OnLogon, ScheduleInterval.Daily, ScheduleInterval.Every3Days, ScheduleInterval.Weekly
    };

    public MainViewModel(
        HardwareInventoryService inventory,
        UpdateCatalogService catalog,
        UnifiedDriverScanService unifiedScan,
        CabVerificationService cabVerifier,
        DriverInstallerService installer,
        RegistryBackupService registryBackup,
        OemVendorService oem,
        MsiModeService msi,
        InputLagTuningService inputLag,
        SchedulerService scheduler,
        TrayService tray,
        DiagnosticLogger logger,
        FeedbackBundleService feedback,
        AppSettingsService settingsService,
        DriverBackupService? driverBackup = null,
        LiveConsoleLogger? consoleLogger = null,
        BackgroundOperationQueue? operationQueue = null)
    {
        _inventory = inventory;
        _catalog = catalog;
        _unifiedScan = unifiedScan;
        _cabVerifier = cabVerifier;
        _installer = installer;
        _registryBackup = registryBackup;
        _oem = oem;
        _msi = msi;
        _inputLag = inputLag;
        _scheduler = scheduler;
        _tray = tray;
        _logger = logger;
        _feedback = feedback;
        _settingsService = settingsService;
        _driverBackup = driverBackup ?? new DriverBackupService();
        _consoleLogger = consoleLogger ?? new LiveConsoleLogger();
        _operationQueue = operationQueue ?? new BackgroundOperationQueue(_consoleLogger, _driverBackup, _catalog, _cabVerifier, _installer);

        _isLoadingSettings = true;
        var s = _settingsService.Load();
        _selectedLanguageCode = s.LanguageCode;
        _themeMode = s.ThemeMode;
        _backdropMode = s.BackdropMode;
        _animationMode = s.AnimationMode;
        _isSidebarCollapsed = s.IsSidebarCollapsed;
        _scanNodeSetting = s.ScanNodeSetting;
        _enableNvidiaSource = s.EnableNvidiaSource;
        _enableAmdSource = s.EnableAmdSource;
        _enableIntelSource = s.EnableIntelSource;
        _enableCatalogSource = s.EnableCatalogSource;
        _enableOemSource = s.EnableOemSource;
        _nvidiaBranch = s.NvidiaBranch;
        _minimizeToTray = s.MinimizeToTray;
        _enableIdleWorkingSetTrim = s.EnableIdleWorkingSetTrim;
        if (s.IgnoredDeviceIds != null)
        {
            foreach (var id in s.IgnoredDeviceIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                _ignoredDeviceIds.Add(id.Trim());
        }
        IgnoredMissingDevicesCount = _ignoredDeviceIds.Count;
        InitializeV3Services(s);
        InitializePerformanceSuite(s);
        InitializeArchAndNotifications(s);
        _isLoadingSettings = false;

        AppFlowDirection = LocalizationService.Instance.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        IsElevated = AdminHelper.IsElevated();

        RebuildLocalizedOptionLists();
        RebuildPerformanceLocalizedChoices();
        RebuildArchAndNotificationLocalizedChoices();
        RefreshHomeDescriptions();
        RefreshIgnoredButtonText();

        LocalizationService.Instance.LanguageChanged += (langCode, isRtl) =>
        {
            AppFlowDirection = isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            RebuildLocalizedOptionLists();
            RebuildPerformanceLocalizedChoices();
            RebuildArchAndNotificationLocalizedChoices();
            RefreshActivePageTitle();
            RefreshHomeDescriptions();
            RefreshV3LocalizedTexts();
            RefreshIgnoredButtonText();
            SyncWizardProperties();
            if (!WizardHasScanned)
                WizardScanSummaryText = LocalizationService.Instance["Wizard.ScanDefaultDesc"];
            if (WizardIncludePerformanceTweaks)
                _ = RefreshWizardPerformanceOptionsAsync();
            RefreshFeedbackPreview();
        };
    }

    public AppSettings SnapshotCurrentSettings() => new()
    {
        LanguageCode = SelectedLanguageCode,
        ThemeMode = ThemeMode,
        BackdropMode = BackdropMode,
        AnimationMode = AnimationMode,
        FrameRateMode = FrameRateMode,
        IsSidebarCollapsed = IsSidebarCollapsed,
        ScanNodeSetting = ScanNodeSetting,
        EnableNvidiaSource = EnableNvidiaSource,
        EnableAmdSource = EnableAmdSource,
        EnableIntelSource = EnableIntelSource,
        EnableCatalogSource = EnableCatalogSource,
        EnableOemSource = EnableOemSource,
        NvidiaBranch = NvidiaBranch,
        MinimizeToTray = MinimizeToTray,
        EnableIdleWorkingSetTrim = EnableIdleWorkingSetTrim,
        CustomBackupRootDir = CustomBackupRootDir,
        AutoBackupBeforeInstall = AutoBackupBeforeInstall,
        AutoCleanSupersededAfterUpdate = AutoCleanSupersededAfterUpdate,
        MaxConcurrentDownloads = MaxConcurrentDownloads,
        IgnoredDeviceIds = _ignoredDeviceIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        Notifications = SnapshotNotificationPreferences()
    };

    private void PersistSettings()
    {
        if (_isLoadingSettings) return;
        var current = SnapshotCurrentSettings();
        _settingsService.Save(current);
        _catalog.ConfigureScanNodes(current.ResolveEffectiveScanNodes());
    }

    partial void OnSelectedLanguageCodeChanged(string value)
    {
        if (_isLoadingSettings) return;
        LocalizationService.Instance.SetLanguage(value);
        PersistSettings();
        StatusMessage = LocalizationService.Instance["Status.Ready"];
    }

    partial void OnThemeModeChanged(string value)
    {
        if (_isLoadingSettings) return;
        PersistSettings();
        ThemeModeChanged?.Invoke(value);
    }

    partial void OnBackdropModeChanged(string value)
    {
        if (_isLoadingSettings) return;
        PersistSettings();
        BackdropModeChanged?.Invoke(value);
    }

    partial void OnAnimationModeChanged(string value)
    {
        if (_isLoadingSettings) return;
        PersistSettings();
        AnimationModeChanged?.Invoke(value);
    }

    partial void OnIsSidebarCollapsedChanged(bool value) => PersistSettings();
    partial void OnScanNodeSettingChanged(string value) => PersistSettings();
    partial void OnEnableNvidiaSourceChanged(bool value) => PersistSettings();
    partial void OnEnableAmdSourceChanged(bool value) => PersistSettings();
    partial void OnEnableIntelSourceChanged(bool value) => PersistSettings();
    partial void OnEnableCatalogSourceChanged(bool value) => PersistSettings();
    partial void OnEnableOemSourceChanged(bool value) => PersistSettings();
    partial void OnNvidiaBranchChanged(string value) => PersistSettings();
    partial void OnEnableIdleWorkingSetTrimChanged(bool value) => PersistSettings();

    partial void OnMinimizeToTrayChanged(bool value)
    {
        PersistSettings();
        MinimizeToTrayChanged?.Invoke(value);
    }

    partial void OnSelectedUpdateStatusKeyChanged(string value) => ApplyUpdateFilter();
    partial void OnSelectedUpdateCategoryChanged(DriverHardwareCategory value) => ApplyUpdateFilter();
    partial void OnUpdateSearchQueryChanged(string value) => ApplyUpdateFilter();
    partial void OnMsiSearchQueryChanged(string value) => ApplyMsiFilter();
    partial void OnFeedbackCategoryChanged(string value) => RefreshFeedbackPreview();
    partial void OnFeedbackUserNoteChanged(string value) => RefreshFeedbackPreview();

    partial void OnTotalDriversCountChanged(int value) => RefreshHomeDescriptions();
    partial void OnUpdatesAvailableCountChanged(int value) => RefreshHomeDescriptions();
    partial void OnMissingDevicesCountChanged(int value) => RefreshHomeDescriptions();
    partial void OnMsiSafeCountChanged(int value) => RefreshHomeDescriptions();
    partial void OnTimerResolutionChanged(TimerResolutionInfo value) => RefreshHomeDescriptions();
    partial void OnScheduleStatusTextChanged(string value) => RefreshHomeDescriptions();

    partial void OnUnlockHighRiskUsbChanged(bool value)
    {
        foreach (var row in _allMsiRows)
        {
            if (row.RiskLevel == MsiRiskLevel.HighRiskLocked)
                row.IsUnlocked = value;
        }
    }

    private void RebuildLocalizedOptionLists()
    {
        var loc = LocalizationService.Instance;

        // Preserve all ComboBox SelectedValue keys across collection rebuilds so WPF TwoWay bindings NEVER clear!
        string savedLang = SelectedLanguageCode;
        string savedTheme = ThemeMode;
        string savedAnim = AnimationMode;
        string savedNodes = ScanNodeSetting;
        string savedBranch = NvidiaBranch;
        string savedStatus = SelectedUpdateStatusKey;
        string savedFbCat = FeedbackCategory;

        bool prevLoading = _isLoadingSettings;
        _isLoadingSettings = true;
        try
        {
            LanguageChoices.Clear();
            LanguageChoices.Add(new NamedOption("auto", loc["Settings.LangAuto"]));
            foreach (var lang in LocalizationService.SupportedLanguages)
                LanguageChoices.Add(new NamedOption(lang.Code, lang.NativeName));

            ThemeChoices.Clear();
            ThemeChoices.Add(new NamedOption("System", loc["Settings.ThemeSystem"]));
            ThemeChoices.Add(new NamedOption("Dark", loc["Settings.ThemeDark"]));
            ThemeChoices.Add(new NamedOption("Light", loc["Settings.ThemeLight"]));

            AnimationChoices.Clear();
            AnimationChoices.Add(new NamedOption("System", loc["Settings.AnimSystem"]));
            AnimationChoices.Add(new NamedOption("Full", loc["Settings.AnimFull"]));
            AnimationChoices.Add(new NamedOption("Reduced", loc["Settings.AnimReduced"]));

            ScanNodeChoices.Clear();
            ScanNodeChoices.Add(new NamedOption("Auto", $"{loc["Settings.NodesAuto"]} ({Math.Clamp(Environment.ProcessorCount, 8, 12)})"));
            foreach (var n in new[] { "4", "6", "8", "12", "16" })
                ScanNodeChoices.Add(new NamedOption(n, n));

            NvidiaBranchChoices.Clear();
            NvidiaBranchChoices.Add(new NamedOption("GameReady", loc["Settings.BranchGameReady"]));
            NvidiaBranchChoices.Add(new NamedOption("Studio", loc["Settings.BranchStudio"]));

            UpdateStatusFilterChoices.Clear();
            UpdateStatusFilterChoices.Add(new NamedOption("All", loc["Updates.FilterAll"]));
            UpdateStatusFilterChoices.Add(new NamedOption("Available", loc["Updates.FilterAvailable"]));
            UpdateStatusFilterChoices.Add(new NamedOption("UpToDate", loc["Updates.FilterUpToDate"]));
            UpdateStatusFilterChoices.Add(new NamedOption("InstalledNewer", loc["Updates.FilterInstalledNewer"]));
            UpdateStatusFilterChoices.Add(new NamedOption("AltBranch", loc["Updates.FilterAltBranch"]));

            FeedbackCategoryChoices.Clear();
            FeedbackCategoryChoices.Add(new NamedOption("Bug", loc["Feedback.CatBug"]));
            FeedbackCategoryChoices.Add(new NamedOption("Match", loc["Feedback.CatMatch"]));
            FeedbackCategoryChoices.Add(new NamedOption("Feature", loc["Feedback.CatFeature"]));
            FeedbackCategoryChoices.Add(new NamedOption("Perf", loc["Feedback.CatPerf"]));

            SelectedLanguageCode = savedLang;
            ThemeMode = savedTheme;
            AnimationMode = savedAnim;
            ScanNodeSetting = savedNodes;
            NvidiaBranch = savedBranch;
            SelectedUpdateStatusKey = savedStatus;
            FeedbackCategory = savedFbCat;
        }
        finally
        {
            _isLoadingSettings = prevLoading;
        }

        OnPropertyChanged(nameof(SelectedLanguageCode));
        OnPropertyChanged(nameof(ThemeMode));
        OnPropertyChanged(nameof(AnimationMode));
        OnPropertyChanged(nameof(ScanNodeSetting));
        OnPropertyChanged(nameof(NvidiaBranch));
        OnPropertyChanged(nameof(SelectedUpdateStatusKey));
        OnPropertyChanged(nameof(FeedbackCategory));
    }

    public void RefreshActivePageTitle()
    {
        var loc = LocalizationService.Instance;
        ActivePageTitle = ActivePageKey switch
        {
            "Dashboard" => loc["Nav.Home"],
            "Updates" => loc["Nav.Updates"],
            "Missing" => loc["Nav.Missing"],
            "Oem" => loc["Nav.Oem"],
            "Tuning" => loc["Nav.Tuning"],
            "Backup" => loc["Nav.Backup"],
            "Console" => loc["Nav.Console"],
            "Schedule" => loc["Nav.Schedule"],
            "Wizard" => loc["Nav.Wizard"],
            "Feedback" => loc["Nav.Feedback"],
            "Settings" => loc["Nav.Settings"],
            _ => loc["Nav.Home"]
        };
    }

    private void RefreshHomeDescriptions()
    {
        var loc = LocalizationService.Instance;
        if (!_scheduleIsRegistered)
            ScheduleStatusText = loc["Schedule.NotRegistered"];
        else if (!string.IsNullOrWhiteSpace(_scheduleRegisteredSummary))
            ScheduleStatusText = _scheduleRegisteredSummary;

        HomeDriversDescription = loc.Format("Home.DriversDesc", TotalDriversCount, UpdatesAvailableCount);
        HomeMissingDescription = loc.Format("Home.MissingDesc", MissingDevicesCount);
        HomeTuningDescription = loc.Format("Home.TuningDesc", TimerResolution.CurrentMs.ToString("F3"), MsiSafeCount);
        HomeScheduleDescription = loc.Format("Home.ScheduleDesc", ScheduleStatusText);
    }

    [RelayCommand]
    public void NavigateTo(string? pageKey)
    {
        if (string.IsNullOrWhiteSpace(pageKey)) return;
        NavigationRequested?.Invoke(pageKey);
    }

    [RelayCommand]
    public void SetUpdateCategory(string? categoryName)
    {
        if (Enum.TryParse<DriverHardwareCategory>(categoryName, ignoreCase: true, out var cat))
            SelectedUpdateCategory = cat;
    }

    [RelayCommand]
    public void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    [RelayCommand]
    public void DismissErrorBanner() => HasErrorBanner = false;

    public void SurfaceErrorBanner(string title, string message)
    {
        ErrorBannerTitle = title;
        ErrorBannerMessage = DiagnosticLogger.SanitizeText(message);
        HasErrorBanner = true;
        RefreshFeedbackPreview();
    }

    [RelayCommand]
    public void OpenFeedbackFromError()
    {
        FeedbackCategory = "Bug";
        RefreshFeedbackPreview();
        NavigateTo("Feedback");
    }

    #region Command Palette (Ctrl+K)

    private IReadOnlyList<CommandPaletteItem> BuildLocalizedPaletteItems()
    {
        var loc = LocalizationService.Instance;
        return new[]
        {
            new CommandPaletteItem("nav.dashboard", loc["Nav.Home"], loc["Home.HardwareDesc"], loc["Nav.Home"], "Navigate", "Dashboard"),
            new CommandPaletteItem("nav.updates", loc["Nav.Updates"], loc["Updates.ScanNow"], loc["Nav.Updates"], "Navigate", "Updates"),
            new CommandPaletteItem("nav.missing", loc["Nav.Missing"], loc["Missing.HeaderDesc"], loc["Nav.Missing"], "Navigate", "Missing"),
            new CommandPaletteItem("nav.oem", loc["Nav.Oem"], loc["Oem.CustomDesc"], loc["Nav.Oem"], "Navigate", "Oem"),
            new CommandPaletteItem("nav.tuning", loc["Nav.Tuning"], loc["Perf.TabArch"], loc["Nav.Tuning"], "Navigate", "Tuning"),
            new CommandPaletteItem("nav.backup", loc["Nav.Backup"], loc["Backup.CreateTitle"], loc["Nav.Backup"], "Navigate", "Backup"),
            new CommandPaletteItem("nav.console", loc["Nav.Console"], loc["Console.QueueSection"], loc["Nav.Console"], "Navigate", "Console"),
            new CommandPaletteItem("nav.schedule", loc["Nav.Schedule"], loc["Schedule.SectionPeriodic"], loc["Nav.Schedule"], "Navigate", "Schedule"),
            new CommandPaletteItem("nav.wizard", loc["Nav.Wizard"], loc["Home.WizardDesc"], loc["Nav.Wizard"], "Navigate", "Wizard"),
            new CommandPaletteItem("nav.feedback", loc["Nav.Feedback"], loc["Feedback.CategoryDesc"], loc["Nav.Feedback"], "Navigate", "Feedback"),
            new CommandPaletteItem("nav.settings", loc["Nav.Settings"], loc["Settings.SectionAppearance"], loc["Nav.Settings"], "Navigate", "Settings"),
            new CommandPaletteItem("act.scan_all", loc["Home.CheckUpdates"], loc["Updates.ScanNow"], loc["Nav.Updates"], "Command", "RunFullScan"),
            new CommandPaletteItem("act.toggle_sidebar", loc["Settings.SidebarTitle"], loc["Settings.SidebarDesc"], loc["Settings.SectionAppearance"], "Command", "ToggleSidebar", "Ctrl+B"),
            new CommandPaletteItem("act.toggle_console", loc["Console.LiveDrawer"], loc["Console.QueueSection"], loc["Nav.Console"], "Command", "ToggleConsoleDrawer", "Ctrl+`"),
            new CommandPaletteItem("act.uac", loc["TitleBar.RunAsAdmin"], loc["Dialog.UacDefaultReason"], "UAC", "Command", "PromptElevation")
        };
    }

    partial void OnCommandPaletteQueryChanged(string value) => RefreshCommandPaletteItems();

    [RelayCommand]
    public void OpenCommandPalette()
    {
        CommandPaletteQuery = string.Empty;
        RefreshCommandPaletteItems();
        IsCommandPaletteOpen = true;
    }

    [RelayCommand]
    public void CloseCommandPalette()
    {
        IsCommandPaletteOpen = false;
    }

    public void RefreshCommandPaletteItems()
    {
        var all = BuildLocalizedPaletteItems();
        var filtered = CommandPaletteEngine.Filter(all, CommandPaletteQuery, maxResults: 12);
        FilteredPaletteItems.Clear();
        foreach (var item in filtered)
            FilteredPaletteItems.Add(item);
        SelectedPaletteItem = FilteredPaletteItems.FirstOrDefault();
    }

    [RelayCommand]
    public void ExecutePaletteItem(CommandPaletteItem? item)
    {
        var target = item ?? SelectedPaletteItem;
        IsCommandPaletteOpen = false;
        if (target == null) return;

        if (target.ActionType.Equals("Navigate", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(target.ActionPayload);
            return;
        }

        switch (target.ActionPayload)
        {
            case "RunFullScan":
                _ = RunFullScanAsync();
                break;
            case "ToggleSidebar":
                ToggleSidebar();
                break;
            case "ToggleConsoleDrawer":
                ToggleConsoleDrawer();
                break;
            case "PromptElevation":
                PromptElevationDialog();
                break;
        }
    }

    #endregion

    #region Guided Wizard (4-Step Beginner Mode)

    [RelayCommand]
    public void WizardNext()
    {
        int prev = _wizard.CurrentStep;
        _wizard.Next();
        SyncWizardProperties();
        if (_wizard.CurrentStep != prev) WizardStepDirectionChanged?.Invoke(1);
    }

    [RelayCommand]
    public void WizardBack()
    {
        int prev = _wizard.CurrentStep;
        _wizard.Back();
        SyncWizardProperties();
        if (_wizard.CurrentStep != prev) WizardStepDirectionChanged?.Invoke(-1);
    }

    partial void OnWizardIncludePerformanceTweaksChanged(bool value)
    {
        _wizard.IncludePerformanceTweaks = value;
        if (value)
            _ = RefreshWizardPerformanceOptionsAsync();
        else
            WizardPerformanceOptions.Clear();
    }

    [RelayCommand]
    public void OpenArchLabFromWizard()
    {
        NavigateTo("Tuning");
        SelectPerformanceTab("Arch");
    }

    [RelayCommand]
    public void WizardReset()
    {
        _wizard.Reset();
        WizardIncludePerformanceTweaks = false;
        WizardRecommendations.Clear();
        WizardPerformanceOptions.Clear();
        WizardScanSummaryText = LocalizationService.Instance["Wizard.ScanDefaultDesc"];
        SyncWizardProperties();
        WizardStepDirectionChanged?.Invoke(-1);
    }

    public async Task RefreshWizardPerformanceOptionsAsync()
    {
        if (!WizardIncludePerformanceTweaks)
        {
            WizardPerformanceOptions.Clear();
            return;
        }

        try
        {
            if (!_tuningLoaded)
            {
                await RefreshHardwareAndTuningAsync();
                _tuningLoaded = true;
            }
            if (!_perfExtendedLoaded)
                await LoadPerformanceExtendedAsync();
            if (CleanupReport.TotalDriverStoreBytes == 0 && CleanupReport.SupersededPackages.Count == 0 && _driversLoaded)
            {
                var rep = await _driverCleanup.ScanAsync(_allInstalledDrivers, _driverBackup);
                ApplyCleanupReport(rep);
            }

            var msiList = _allMsiRows.Select(r => r.Source).ToList();
            var lagList = InputLagSettings.ToList();
            var disksList = DiskHealthItems.ToList();

            _wizard.PopulatePerformanceOptions(
                DynamicProfile,
                msiList,
                lagList,
                MemoryStatus,
                CleanupReport,
                BcdAuditReport,
                disksList);

            WizardPerformanceOptions.Clear();
            foreach (var opt in _wizard.GetVisiblePerformanceOptions())
                WizardPerformanceOptions.Add(new WizardPerformanceOptionRowViewModel(opt));
        }
        catch (Exception ex)
        {
            _logger.Warn("Wizard", $"Performance options refresh warning: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task WizardRunSmartScanAsync()
    {
        if (IsBusy) return;
        await RunFullScanAsync();

        _wizard.PopulateScanResults(_allUpdateRows.Select(r => r.Result), MissingDevices);
        WizardRecommendations.Clear();
        foreach (var rec in _wizard.SafeRecommendations)
            WizardRecommendations.Add(new WizardRecommendationRowViewModel(rec));

        if (WizardIncludePerformanceTweaks)
            await RefreshWizardPerformanceOptionsAsync();

        WizardHasScanned = true;
        WizardScanSummaryText = WizardRecommendations.Count == 0
            ? LocalizationService.Instance["Updates.StatusUpToDate"]
            : $"{WizardRecommendations.Count} — {LocalizationService.Instance["Wizard.Step3Title"]}";

        _wizard.GoToStep(3);
        SyncWizardProperties();
        WizardStepDirectionChanged?.Invoke(1);
    }

    [RelayCommand]
    public async Task WizardApplyAndFinishAsync()
    {
        var selectedIds = WizardRecommendations
            .Where(r => r.IsSelected && r.IsUpdateCandidate)
            .Select(r => r.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (selectedIds.Count > 0)
        {
            foreach (var row in _allUpdateRows)
                row.IsSelected = selectedIds.Contains(row.Device.InstanceId);

            await VerifyAndInstallSelectedDriversAsync();
        }

        // Apply optional performance & cleanup actions ONLY when explicitly opted in by the user,
        // reusing 100% of existing atomic backup, confirmation, UAC-cancel-safe elevation, and rollback pipelines.
        if (WizardIncludePerformanceTweaks)
        {
            var selectedPerf = WizardPerformanceOptions
                .Where(o => o.IsEnabled && !o.IsLinkOnly && o.IsSelected)
                .ToList();

            foreach (var opt in selectedPerf)
            {
                switch (opt.Kind)
                {
                    case WizardPerformanceOptionKind.SafeMsiMode:
                        var safeToEnable = _allMsiRows
                            .Where(r => r.RiskLevel == MsiRiskLevel.SafeRecommended && !r.MsiSupported)
                            .ToList();
                        if (safeToEnable.Count > 0)
                        {
                            foreach (var row in safeToEnable) row.MsiSupported = true;
                            await ApplyMsiChangesAsync();
                            // If elevation was cancelled/declined, revert uncommitted UI flags cleanly
                            if (!IsElevated)
                            {
                                foreach (var row in safeToEnable) row.MsiSupported = false;
                            }
                        }
                        break;

                    case WizardPerformanceOptionKind.WindowsLatencyPreset:
                        await ApplySafeInputLagPresetAsync();
                        break;

                    case WizardPerformanceOptionKind.StandbyMemoryPurge:
                        await PurgeStandbyMemoryAsync();
                        break;

                    case WizardPerformanceOptionKind.SafeDriverStoreCleanup:
                        if (CleanupReport.KernCacheBytes > 0)
                            await CleanKernTempCacheAsync();

                        if (SupersededDriverPackages.Any(p => !p.IsActiveOnDevice && !p.IsProtectedCritical))
                        {
                            bool hasValidBackup = _driverBackup
                                .ListSnapshots()
                                .Any(s => DriverBackupService.ValidateBackupIntegrity(s.SnapshotDirectory).IsValid);

                            if (hasValidBackup)
                                await CleanSupersededDriversAsync();
                            else
                                StatusMessage = LocalizationService.Instance["Wizard.PerfCleanupNeedsBackup"];
                        }
                        break;
                }
            }
        }

        if (WizardEnableWeeklySchedule)
        {
            SelectedScheduleInterval = ScheduleInterval.Weekly;
            ScheduleShowNotifications = true;
            MinimizeToTray = false;
            await SaveScheduleAsync();
        }

        NavigateTo("Dashboard");
    }

    [RelayCommand]
    public void WizardFinishReportOnly() => NavigateTo("Dashboard");

    private void SyncWizardProperties()
    {
        WizardCurrentStep = _wizard.CurrentStep;
        var loc = LocalizationService.Instance;
        WizardStepTitle = WizardCurrentStep switch
        {
            1 => loc["Wizard.Step1Title"],
            2 => loc["Wizard.Step2Title"],
            3 => loc["Wizard.Step3Title"],
            4 => loc["Wizard.Step4Title"],
            _ => loc["Nav.Wizard"]
        };
        WizardHasScanned = _wizard.HasCompletedScan;
    }

    #endregion

    #region Feedback & Error Diagnostics

    public FeedbackSubmissionDraft BuildFeedbackDraft() => new()
    {
        Category = FeedbackCategoryChoices.FirstOrDefault(c => c.Key == FeedbackCategory)?.Label ?? FeedbackCategory,
        UserNote = FeedbackUserNote,
        AppVersion = "2.0.0",
        SystemInfo = SystemInfo,
        LastErrorSummary = _logger.GetLastError()?.ExceptionSummary ?? _logger.GetLastError()?.Message ?? ErrorBannerMessage,
        RecentLogs = _logger.ExportRecentLogsAsText(60),
        TotalDriversCount = TotalDriversCount,
        UpdatesAvailableCount = UpdatesAvailableCount,
        MissingDevicesCount = MissingDevicesCount
    };

    [RelayCommand]
    public void RefreshFeedbackPreview()
    {
        FeedbackPreviewText = _feedback.BuildSanitizedMarkdownReport(BuildFeedbackDraft());
    }

    [RelayCommand]
    public void CopyFeedbackMarkdown()
    {
        try
        {
            Clipboard.SetText(_feedback.BuildSanitizedMarkdownReport(BuildFeedbackDraft()));
            FeedbackActionStatus = LocalizationService.Instance["Feedback.CopyMarkdown"] + " ✓";
            StatusMessage = FeedbackActionStatus;
        }
        catch (Exception ex)
        {
            _logger.Error("Feedback", "Clipboard copy failed.", ex);
            FeedbackActionStatus = ex.Message;
        }
    }

    [RelayCommand]
    public void ExportFeedbackZip()
    {
        try
        {
            string zipPath = _feedback.CreateDiagnosticZipBundle(BuildFeedbackDraft());
            FeedbackActionStatus = Path.GetFileName(zipPath);
            StatusMessage = FeedbackActionStatus;
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{zipPath}\"", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.Error("Feedback", "Zip export failed.", ex);
            SurfaceErrorBanner("Diagnostic Bundle Error", ex.Message);
        }
    }

    [RelayCommand]
    public void OpenGitHubIssueFeedback() => OpenUrl(_feedback.BuildGitHubIssueUrl(BuildFeedbackDraft()));

    [RelayCommand]
    public void OpenEmailFeedback() => OpenUrl(_feedback.BuildMailtoUrl(BuildFeedbackDraft()));

    #endregion

    #region Core Lifecycle, Lazy Loading & Parallel Streaming Scan

    public async Task InitializeAsync()
    {
        try
        {
            var cfg = _scheduler.LoadConfig();
            SelectedScheduleInterval = cfg.Interval;
            ScheduleTimeOfDay = string.IsNullOrWhiteSpace(cfg.TimeOfDay) ? "10:00" : cfg.TimeOfDay;
            ScheduleShowNotifications = cfg.ShowNotifications;
            _scheduleIsRegistered = cfg.IsTaskRegistered;
            _scheduleRegisteredSummary = cfg.IsTaskRegistered ? $"{cfg.Interval} ({cfg.NextRunTime})" : string.Empty;
            ScheduleStatusText = cfg.IsTaskRegistered
                ? _scheduleRegisteredSummary
                : LocalizationService.Instance["Schedule.NotRegistered"];
            LastCheckSummary = _scheduler.LoadLastCheckSummary();
            if (LastCheckSummary != null)
            {
                TotalDriversCount = LastCheckSummary.TotalDriversScanned;
                UpdatesAvailableCount = LastCheckSummary.UpdatesAvailableCount;
                MissingDevicesCount = LastCheckSummary.MissingDevicesCount;
            }

            var sysInfo = await _inventory.GetSystemHardwareInfoAsync();
            SystemInfo = sysInfo;
            IsElevated = sysInfo.IsElevated;
            GpuSummaryText = sysInfo.Gpus.Count > 0 ? string.Join(" + ", sysInfo.Gpus) : "-";
            TimerResolution = InputLagTuningService.QueryTimerResolution();
            RefreshHomeDescriptions();
            _ = LoadHomeStorageHealthQuietAsync();

            StatusMessage = LocalizationService.Instance["Status.Ready"];

            if (EnableIdleWorkingSetTrim)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1200).ConfigureAwait(false);
                    MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
                });
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Init", "Hardware initialization failed.", ex);
            SurfaceErrorBanner("Initialization Error", ex.Message);
        }
    }

    public async Task EnsurePageLoadedAsync(string pageKey)
    {
        if (pageKey == "Feedback")
        {
            RefreshFeedbackPreview();
            return;
        }
        if (IsBusy) return;

        switch (pageKey)
        {
            case "Missing" when !_driversLoaded:
                await LoadDriversInventoryOnlyAsync();
                break;
            case "Oem" when !_oemLoaded:
                await LoadOemOnlyAsync();
                break;
            case "Tuning" when !_tuningLoaded:
                await LoadTuningOnlyAsync();
                break;
            case "Backup":
                await EnsureBackupPageLoadedAsync();
                break;
            case "Console":
                RefreshQueueSummaryUi();
                break;
            case "Schedule" when !_scheduleLoaded:
                LoadScheduleAndBackups();
                _scheduleLoaded = true;
                break;
        }
    }

    private async Task LoadDriversInventoryOnlyAsync()
    {
        IsBusy = true;
        try
        {
            if (string.IsNullOrWhiteSpace(SystemInfo.OsBuild))
                SystemInfo = await _inventory.GetSystemHardwareInfoAsync();

            var (drivers, missing) = await _inventory.ScanDevicesAsync(SystemInfo);
            _allInstalledDrivers = drivers;
            _driversLoaded = true;
            TotalDriversCount = drivers.Count;
            MissingDevicesCount = missing.Count;
            ExtendedInfsCount = drivers.Count(d => d.ExtendedInfs.Count > 0);

            if (drivers.Any(d => d.NeedsRestart))
            {
                RebootRequired = true;
                RebootMessage = string.Empty;
            }

            _localOemSubsysVendor = drivers
                .Where(d => !string.IsNullOrWhiteSpace(d.OemSubsysVendorCode))
                .GroupBy(d => d.OemSubsysVendorCode!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();

            _allMissingDevices.Clear();
            _allMissingDevices.AddRange(missing);
            RebuildVisibleMissingDevices();

            if (EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
        }
        catch (Exception ex)
        {
            _logger.Error("Inventory", "Device inventory scan failed.", ex);
            SurfaceErrorBanner("Inventory Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadOemOnlyAsync()
    {
        IsBusy = true;
        try
        {
            if (string.IsNullOrWhiteSpace(SystemInfo.OsBuild))
                SystemInfo = await _inventory.GetSystemHardwareInfoAsync();
            var oemRes = await _oem.QueryDetectedSystemAsync(SystemInfo);
            ApplyOemResult(oemRes);
            _oemLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.Error("OEM", "OEM lookup failed.", ex);
            SurfaceErrorBanner("OEM Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadTuningOnlyAsync()
    {
        IsBusy = true;
        try
        {
            var msiList = await _msi.EnumeratePciDevicesAsync();
            _allMsiRows.Clear();
            foreach (var item in msiList)
            {
                var vm = new MsiDeviceRowViewModel(item);
                if (vm.RiskLevel == MsiRiskLevel.HighRiskLocked)
                    vm.IsUnlocked = UnlockHighRiskUsb;
                _allMsiRows.Add(vm);
            }
            MsiSafeCount = msiList.Count(d => d.RiskLevel == MsiRiskLevel.SafeRecommended);
            ApplyMsiFilter();

            await RefreshInputLagAsync();
            await LoadPerformanceExtendedAsync();
            _tuningLoaded = true;
            if (EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
        }
        catch (Exception ex)
        {
            _logger.Error("Tuning", "MSI/InputLag read failed.", ex);
            SurfaceErrorBanner("MSI / Latency Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void RefreshTimerResolutionQuiet() => TimerResolution = InputLagTuningService.QueryTimerResolution();

    [RelayCommand]
    public async Task RefreshHardwareAndTuningAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var sysInfo = await _inventory.GetSystemHardwareInfoAsync();
            SystemInfo = sysInfo;
            IsElevated = sysInfo.IsElevated;
            GpuSummaryText = sysInfo.Gpus.Count > 0 ? string.Join(" + ", sysInfo.Gpus) : "-";

            var scanTask = _inventory.ScanDevicesAsync(sysInfo);
            var oemTask = _oem.QueryDetectedSystemAsync(sysInfo);
            var msiTask = _msi.EnumeratePciDevicesAsync();
            var lagTask = _inputLag.InspectAllAsync();

            await Task.WhenAll(scanTask, oemTask, msiTask, lagTask);

            var (drivers, missing) = scanTask.Result;
            _allInstalledDrivers = drivers;
            _driversLoaded = true;
            TotalDriversCount = drivers.Count;
            MissingDevicesCount = missing.Count;
            ExtendedInfsCount = drivers.Count(d => d.ExtendedInfs.Count > 0);

            _localOemSubsysVendor = drivers
                .Where(d => !string.IsNullOrWhiteSpace(d.OemSubsysVendorCode))
                .GroupBy(d => d.OemSubsysVendorCode!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();

            _allMissingDevices.Clear();
            _allMissingDevices.AddRange(missing);
            RebuildVisibleMissingDevices();

            ApplyOemResult(oemTask.Result);
            _oemLoaded = true;

            _allMsiRows.Clear();
            foreach (var item in msiTask.Result)
            {
                var vm = new MsiDeviceRowViewModel(item);
                if (vm.RiskLevel == MsiRiskLevel.HighRiskLocked) vm.IsUnlocked = UnlockHighRiskUsb;
                _allMsiRows.Add(vm);
            }
            MsiSafeCount = msiTask.Result.Count(d => d.RiskLevel == MsiRiskLevel.SafeRecommended);
            ApplyMsiFilter();

            ApplyInputLagSnapshot(lagTask.Result);
            _tuningLoaded = true;

            StatusMessage = LocalizationService.Instance["Status.Ready"];
            if (EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
        }
        catch (Exception ex)
        {
            _logger.Error("HardwareRefresh", "Full hardware refresh failed.", ex);
            SurfaceErrorBanner("Hardware Scan Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RunFullScanAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ProgressValue = 0;

        try
        {
            if (!_driversLoaded || _allInstalledDrivers.Count == 0)
            {
                IsBusy = false;
                await LoadDriversInventoryOnlyAsync();
                IsBusy = true;
            }

            _allUpdateRows.Clear();
            FilteredUpdateRows.Clear();

            var currentSettings = SnapshotCurrentSettings();
            var loc = LocalizationService.Instance;

            // Progressive streaming into UI as each parallel scan node finishes!
            var progress = new Progress<UnifiedScanProgress>(p =>
            {
                ProgressValue = p.Completed;
                ProgressMax = Math.Max(1, p.Total);
                ProgressText = loc.Format("Updates.ScanProgress", p.Completed, p.Total, p.ActiveNodes, p.ElapsedSeconds, p.CurrentDevice);

                if (p.LatestResult != null)
                {
                    var row = new DriverUpdateRowViewModel(p.LatestResult, _allUpdateRows.Count);
                    AttachUpdateRowHandlers(row);
                    _allUpdateRows.Add(row);
                    if (MatchesCurrentUpdateFilters(row))
                        FilteredUpdateRows.Add(row);
                    RefreshUpdateSelectionSummary();
                }
            });

            var report = await _unifiedScan.ScanAllAsync(
                _allInstalledDrivers,
                SystemInfo,
                currentSettings,
                _localOemSubsysVendor,
                maxCatalogTargets: 25,
                progress: progress);

            // Final sorted pass
            _allUpdateRows.Clear();
            int idx = 0;
            foreach (var r in report.Results)
            {
                var row = new DriverUpdateRowViewModel(r, idx++);
                AttachUpdateRowHandlers(row);
                _allUpdateRows.Add(row);
            }

            UpdatesAvailableCount = report.Results.Count(r => r.Status == DriverComparisonStatus.UpdateAvailable);
            ApplyUpdateFilter();

            var summary = new LastCheckSummary
            {
                CheckedAt = DateTimeOffset.Now,
                TotalDriversScanned = _allInstalledDrivers.Count,
                UpdatesAvailableCount = UpdatesAvailableCount,
                MissingDevicesCount = MissingDevicesCount,
                UpdateTitles = report.Results.Where(r => r.Status == DriverComparisonStatus.UpdateAvailable && r.BestCandidate != null)
                    .Select(r => $"{r.Device.DeviceName} -> {r.BestCandidate!.Version} ({r.SourceLabel})").ToList()
            };
            _scheduler.SaveLastCheckSummary(summary);
            LastCheckSummary = summary;

            StatusMessage = loc.Format("Updates.ScanDone",
                Math.Round(report.RemoteScanElapsedMs / 1000.0, 1),
                report.ScanNodesUsed,
                UpdatesAvailableCount,
                report.Results.Count);
            ProgressText = string.Empty;

            if (EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
        }
        catch (Exception ex)
        {
            _logger.Error("UnifiedScan", "Parallel driver scan failed.", ex);
            SurfaceErrorBanner("Driver Scan Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task VerifyAndInstallSelectedDriversAsync()
    {
        var selected = _allUpdateRows.Where(r => r.IsSelected && r.CanInstall && r.Best != null).ToList();
        if (selected.Count == 0) return;

        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonInstall"]))
            return;

        IsBusy = true;
        ProgressMax = selected.Count;
        ProgressValue = 0;

        try
        {
            foreach (var row in selected)
            {
                var statusProg = new Progress<string>(msg => ProgressText = $"{row.DeviceName}: {msg}");
                var verification = await _cabVerifier.DownloadAndVerifyAsync(row.Device, row.Best!, SystemInfo.CpuVendor, statusProg);

                if (!verification.IsVerified)
                {
                    row.VerificationBadge = "FAILED";
                    row.InstallStatusMessage = verification.FailureReason;
                    _logger.Warn("CabVerify", $"{row.DeviceName}: {verification.FailureReason}");
                    ProgressValue++;
                    continue;
                }

                string shaShort = string.IsNullOrWhiteSpace(verification.ActualSha1) ? "OK" : verification.ActualSha1[..8].ToUpperInvariant();
                row.VerificationBadge = $"SHA-1:{shaShort} | WHCP ✓ | INF ✓";

                var installResult = await _installer.InstallVerifiedDriverAsync(row.Device, verification, statusProg);
                if (installResult.Success)
                {
                    row.IsSelected = false;
                    row.InstallStatusMessage = installResult.RebootRequired ? "Installed (Restart required)" : "Installed";
                    if (installResult.RebootRequired)
                    {
                        RebootRequired = true;
                        RebootMessage = row.DeviceName;
                    }
                }
                else
                {
                    row.InstallStatusMessage = installResult.ErrorMessage;
                    _logger.Error("Install", $"{row.DeviceName}: {installResult.ErrorMessage}");
                    SurfaceErrorBanner("Driver Install Error", $"{row.DeviceName}: {installResult.ErrorMessage}");
                }
                ProgressValue++;
            }

            LoadScheduleAndBackups();
            ProgressText = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Error("Install", "Install flow failed.", ex);
            SurfaceErrorBanner("Driver Install Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SearchAndInstallMissingDeviceAsync(MissingDeviceItem? item)
    {
        if (item == null || !item.IsSearchableInCatalog) return;
        IsBusy = true;
        try
        {
            var matchedDriver = _allInstalledDrivers.FirstOrDefault(d =>
                d.InstanceId.Equals(item.InstanceId, StringComparison.OrdinalIgnoreCase)) ?? new InstalledDriver
            {
                DeviceName = item.DeviceName,
                InstanceId = item.InstanceId,
                DeviceClass = item.DeviceClass,
                HardwareIds = item.HardwareIds,
                CompatibleIds = item.CompatibleIds
            };

            var res = await _catalog.CheckSingleDeviceAsync(matchedDriver, SystemInfo.Architecture, _localOemSubsysVendor);
            if (res.BestCandidate == null)
            {
                string note = item.Category == MissingDeviceCategory.ByDesignEmptySwComponent
                    ? LocalizationService.Instance["Missing.CatalogNoneHarmless"]
                    : LocalizationService.Instance["Missing.CatalogNone"];
                ReplaceMissingDeviceItem(item.InstanceId, item with { CatalogCheckNote = note });
                StatusMessage = $"{item.DeviceName}: {note}";
                return;
            }

            if (item.Category == MissingDeviceCategory.ByDesignEmptySwComponent)
            {
                ReplaceMissingDeviceItem(item.InstanceId, item with
                {
                    Category = MissingDeviceCategory.MissingComponentInCatalog,
                    ReasonLabel = LocalizationService.Instance["Missing.CatCatalogAvailable"],
                    CatalogCheckNote = $"{res.BestCandidate.Title} ({res.BestCandidate.Version})"
                });
            }

            var existing = _allUpdateRows.FirstOrDefault(r => r.Device.InstanceId.Equals(item.InstanceId, StringComparison.OrdinalIgnoreCase));
            if (existing != null) _allUpdateRows.Remove(existing);
            var newRow = new DriverUpdateRowViewModel(res with { Category = HardwareCategoryClassifier.Classify(matchedDriver) }) { IsSelected = true };
            AttachUpdateRowHandlers(newRow);
            _allUpdateRows.Insert(0, newRow);
            ApplyUpdateFilter();
            NavigateTo("Updates");
        }
        catch (Exception ex)
        {
            _logger.Error("MissingSearch", "Missing device catalog search failed.", ex);
            SurfaceErrorBanner("Catalog Search Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RestartMissingDeviceAsync(MissingDeviceItem? item)
    {
        if (item == null || !item.CanRestartDevice) return;
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Missing.AdminRequired"])) return;

        IsBusy = true;
        try
        {
            var res = await _remediation.RestartDeviceAsync(item.InstanceId, _consoleLogger);
            if (res.Success)
            {
                StatusMessage = LocalizationService.Instance.Format("Missing.RestartSuccess", item.DeviceName);
                if (res.RebootRequired)
                {
                    RebootRequired = true;
                    RebootMessage = item.DeviceName;
                }
                IsBusy = false;
                await LoadDriversInventoryOnlyAsync();
            }
            else
            {
                SurfaceErrorBanner(LocalizationService.Instance["Missing.RestartFailedTitle"], res.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Remediation", "Restart device failed.", ex);
            SurfaceErrorBanner(LocalizationService.Instance["Missing.RestartFailedTitle"], ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task BackupAndDisableMissingDeviceAsync(MissingDeviceItem? item)
    {
        if (item == null || !item.CanBackupAndDisable) return;
        if (DeviceRemediationService.IsCriticalClass(item.DeviceClass, item.InstanceId))
        {
            SurfaceErrorBanner(LocalizationService.Instance["Missing.CriticalBlockedTitle"],
                LocalizationService.Instance.Format("Missing.CriticalBlockedMsg", item.DeviceClass));
            return;
        }

        bool confirmed = KernDialogService.ShowConfirm(
            LocalizationService.Instance["Missing.BackupAndDisable"],
            LocalizationService.Instance.Format("Missing.DisableConfirmMsg", item.DeviceName, item.InstanceId));
        if (!confirmed) return;

        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Missing.AdminRequired"])) return;

        IsBusy = true;
        try
        {
            var res = await _remediation.BackupAndDisableDeviceAsync(item, _driverBackup, SystemInfo, _consoleLogger);
            if (res.Success)
            {
                StatusMessage = LocalizationService.Instance.Format("Missing.DisableSuccess", item.DeviceName);
                if (res.RebootRequired)
                {
                    RebootRequired = true;
                    RebootMessage = item.DeviceName;
                }
                IsBusy = false;
                await LoadDriversInventoryOnlyAsync();
            }
            else
            {
                SurfaceErrorBanner(LocalizationService.Instance["Missing.DisableFailedTitle"], res.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Remediation", "Disable device failed.", ex);
            SurfaceErrorBanner(LocalizationService.Instance["Missing.DisableFailedTitle"], ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void IgnoreMissingDevice(MissingDeviceItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.InstanceId)) return;
        _ignoredDeviceIds.Add(item.InstanceId);
        PersistSettings();
        RebuildVisibleMissingDevices();
        StatusMessage = LocalizationService.Instance.Format("Missing.IgnoredToast", item.DeviceName);
    }

    [RelayCommand]
    public void RestoreIgnoredDevice(MissingDeviceItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.InstanceId)) return;
        _ignoredDeviceIds.Remove(item.InstanceId);
        PersistSettings();
        RebuildVisibleMissingDevices();
        StatusMessage = LocalizationService.Instance.Format("Missing.RestoredToast", item.DeviceName);
    }

    [RelayCommand]
    public void ToggleShowIgnoredMissingDevices()
    {
        ShowIgnoredMissingDevices = !ShowIgnoredMissingDevices;
        RebuildVisibleMissingDevices();
    }

    [RelayCommand]
    public void CopyOemModelOrSku()
    {
        string valueToCopy = !string.IsNullOrWhiteSpace(OemResult.CleanProductNumber)
            ? OemResult.CleanProductNumber
            : OemResult.DetectedModel;
        if (string.IsNullOrWhiteSpace(valueToCopy)) return;

        try
        {
            Clipboard.SetText(valueToCopy);
            StatusMessage = LocalizationService.Instance.Format("Oem.CopiedSkuToast", valueToCopy);
        }
        catch (Exception ex)
        {
            _logger.Warn("Clipboard", $"Copy SKU failed: {ex.Message}");
        }
    }

    private void ReplaceMissingDeviceItem(string instanceId, MissingDeviceItem updated)
    {
        int idx = _allMissingDevices.FindIndex(x => x.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _allMissingDevices[idx] = updated;
        RebuildVisibleMissingDevices();
    }

    private void RebuildVisibleMissingDevices()
    {
        MissingDevices.Clear();
        int ignoredPresentCount = 0;
        int activeCount = 0;

        foreach (var raw in _allMissingDevices)
        {
            bool isIgnored = _ignoredDeviceIds.Contains(raw.InstanceId);
            if (isIgnored)
            {
                ignoredPresentCount++;
                if (!ShowIgnoredMissingDevices) continue;
            }
            else
            {
                activeCount++;
            }

            MissingDevices.Add(raw with { IsIgnored = isIgnored });
        }

        MissingDevicesCount = activeCount;
        IgnoredMissingDevicesCount = Math.Max(ignoredPresentCount, _ignoredDeviceIds.Count);
        RefreshIgnoredButtonText();
    }

    private void RefreshIgnoredButtonText()
    {
        var loc = LocalizationService.Instance;
        ShowIgnoredButtonText = ShowIgnoredMissingDevices
            ? loc.Format("Missing.HideIgnoredBtn", IgnoredMissingDevicesCount)
            : loc.Format("Missing.ShowIgnoredBtn", IgnoredMissingDevicesCount);
    }

    [RelayCommand]
    public async Task QueryCustomOemModelAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomOemModel)) return;
        IsBusy = true;
        try
        {
            var res = await _oem.QueryCustomModelAsync(CustomOemVendor, CustomOemModel, SystemInfo);
            ApplyOemResult(res);
            StatusMessage = res.StatusMessage;
        }
        catch (Exception ex)
        {
            _logger.Error("OEMCustom", "Custom OEM query failed.", ex);
            SurfaceErrorBanner("OEM Query Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ResetOemToDetectedSystemAsync()
    {
        IsBusy = true;
        try
        {
            var res = await _oem.QueryDetectedSystemAsync(SystemInfo);
            ApplyOemResult(res);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplyMsiChangesAsync()
    {
        var dirty = _allMsiRows.Where(r => r.IsDirty).Select(r => r.ToUpdatedEntry()).ToList();
        if (dirty.Count == 0) return;
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonMsi"])) return;

        try
        {
            var beforeSnap = await CaptureCurrentPerformanceSnapshotAsync("Before MSI", includeJitter: false);
            var snap = _msi.ApplyChanges(dirty, allowHighRiskUnlock: UnlockHighRiskUsb);
            _perfSnapshot.SavePendingRebootBeforeSnapshot(beforeSnap);
            LoadScheduleAndBackups();
            RebootRequired = true;
            RebootMessage = $"MSI Mode backup ID: {snap.Id}";
        }
        catch (Exception ex)
        {
            _logger.Error("MSI", "MSI apply failed.", ex);
            SurfaceErrorBanner("MSI Mode Error", ex.Message);
        }
    }

    [RelayCommand]
    public async Task RefreshInputLagAsync()
    {
        var snap = await _inputLag.InspectAllAsync();
        ApplyInputLagSnapshot(snap);
    }

    private void ApplyInputLagSnapshot(InputLagSnapshot snap)
    {
        InputLagSnapshot = snap;
        TimerResolution = snap.TimerResolution;
        InputLagSettings.Clear();
        foreach (var s in snap.Settings) InputLagSettings.Add(s);
        NetworkAdapters.Clear();
        foreach (var n in snap.NetworkAdapters) NetworkAdapters.Add(n);
        PowerPlans.Clear();
        foreach (var p in snap.PowerPlans) PowerPlans.Add(p);
        SelectedPowerPlan = PowerPlans.FirstOrDefault(p => p.IsActive);
    }

    [RelayCommand]
    public void RefreshTimerResolutionOnly() => TimerResolution = InputLagTuningService.QueryTimerResolution();

    [RelayCommand]
    public async Task ApplySafeInputLagPresetAsync()
    {
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonTuning"])) return;
        try
        {
            var beforeSnap = await CaptureCurrentPerformanceSnapshotAsync("Before Safe Profile", includeJitter: false);
            _inputLag.ApplySafeGamingPreset();
            await RefreshInputLagAsync();
            LoadScheduleAndBackups();
            var afterSnap = await CaptureCurrentPerformanceSnapshotAsync("After Safe Profile", includeJitter: false);
            ApplyComparisonReport(PerformanceSnapshotService.Compare(beforeSnap, afterSnap, isPostRebootVerified: false));
        }
        catch (Exception ex)
        {
            _logger.Error("InputLag", "Gaming preset failed.", ex);
            SurfaceErrorBanner("Input Lag Error", ex.Message);
        }
    }

    [RelayCommand]
    public async Task ToggleInputLagSettingAsync(InputLagSetting? setting)
    {
        if (setting == null) return;
        bool needsAdmin = !setting.Key.Equals("Windows_GameMode", StringComparison.OrdinalIgnoreCase);
        if (needsAdmin && !EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonTuning"])) return;
        try
        {
            _inputLag.ToggleSetting(setting.Key, !setting.IsOptimal);
            await RefreshInputLagAsync();
            LoadScheduleAndBackups();
            if (setting.Key == "Windows_HAGS")
            {
                RebootRequired = true;
                RebootMessage = "HAGS";
            }
        }
        catch (Exception ex)
        {
            _logger.Error("InputLag", "Setting toggle failed.", ex);
            SurfaceErrorBanner("Input Lag Error", ex.Message);
        }
    }

    [RelayCommand]
    public async Task ToggleNtRtf64Async(NetworkAdapterLatencyInfo? adapter)
    {
        if (adapter == null || !adapter.HasNtRtf64Binding) return;
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonTuning"])) return;
        await _inputLag.ToggleNtRtf64BindingAsync(adapter.Name, !adapter.NtRtf64Enabled);
        await RefreshInputLagAsync();
    }

    [RelayCommand]
    public async Task ApplySelectedPowerPlanAsync()
    {
        if (SelectedPowerPlan == null) return;
        await _inputLag.SetActivePowerPlanAsync(SelectedPowerPlan.Guid);
        await RefreshInputLagAsync();
    }

    [RelayCommand]
    public async Task SetUsb3LpmOffAsync()
    {
        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonTuning"])) return;
        await _inputLag.SetAcUsb3LinkPowerManagementAsync(0);
        await RefreshInputLagAsync();
    }

    [RelayCommand]
    public async Task SaveScheduleAsync()
    {
        var cfg = new ScheduleConfig
        {
            Interval = SelectedScheduleInterval,
            TimeOfDay = ScheduleTimeOfDay,
            ShowNotifications = ScheduleShowNotifications,
            MinimizeToTray = MinimizeToTray
        };
        var (ok, msg, updated) = await _scheduler.SaveAndApplyScheduleAsync(cfg);
        _scheduleIsRegistered = updated.IsTaskRegistered;
        _scheduleRegisteredSummary = updated.IsTaskRegistered ? $"{updated.Interval} ({updated.NextRunTime})" : string.Empty;
        ScheduleStatusText = updated.IsTaskRegistered
            ? _scheduleRegisteredSummary
            : LocalizationService.Instance["Schedule.NotRegistered"];
        StatusMessage = msg;
        if (!ok) SurfaceErrorBanner("Task Scheduler Error", msg);
    }

    [RelayCommand]
    public void SendTestNotification()
    {
        SendTestPolicyNotification();
    }

    [RelayCommand]
    public async Task RollbackBackupAsync(BackupSnapshot? snapshot)
    {
        if (snapshot == null) return;
        bool confirmed = KernDialogService.ShowRestoreConfirmation(
            string.IsNullOrWhiteSpace(snapshot.Description) ? snapshot.Id : snapshot.Description,
            snapshot.Type == BackupSnapshotType.Driver ? Math.Max(1, snapshot.ExportedOriginalInfs.Count) : Math.Max(1, snapshot.RegistryChanges.Count),
            IsElevated);
        if (!confirmed) return;

        if (!EnsureAdminOrPrompt(LocalizationService.Instance["Dialog.UacReasonRollback"])) return;

        IsBusy = true;
        try
        {
            if (snapshot.Type == BackupSnapshotType.Driver)
            {
                var (_, _, reboot) = await _installer.RollbackDriverSnapshotAsync(snapshot);
                if (reboot) { RebootRequired = true; RebootMessage = snapshot.DeviceName; }
            }
            else
            {
                _registryBackup.RollbackSnapshot(snapshot);
                await RefreshInputLagAsync();
            }
            LoadScheduleAndBackups();
        }
        catch (Exception ex)
        {
            _logger.Error("Rollback", "Rollback failed.", ex);
            SurfaceErrorBanner("Rollback Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void OpenBackupFolder(BackupSnapshot? snapshot)
    {
        string dir = snapshot?.BackupDirectory ?? SentinelPaths.BaseDataDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }

    [RelayCommand]
    public void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); }
        catch (Exception ex) { _logger.Error("OpenUrl", url, ex); SurfaceErrorBanner("Link Error", ex.Message); }
    }

    [RelayCommand]
    public void RelaunchAsAdmin()
    {
        if (IsElevated) return;

        var result = _elevationRelaunch.TryRelaunchAsAdministrator(
            shutdownCurrentProcess: () => Application.Current?.Shutdown(0),
            arguments: "--elevated-relaunch");

        var loc = LocalizationService.Instance;
        switch (result.Outcome)
        {
            case ElevationRelaunchOutcome.Launched:
                _logger.Info("Elevation", $"Elevated KERN instance launched (PID={result.LaunchedProcessId}); closing standard instance.");
                break;

            case ElevationRelaunchOutcome.CancelledByUser:
                _logger.Info("Elevation", "Administrator UAC prompt was declined by user (ERROR_CANCELLED 1223); continuing in standard mode.");
                StatusMessage = loc["Dialog.UacCancelledStatus"];
                WindowRestoreRequested?.Invoke();
                break;

            case ElevationRelaunchOutcome.Failed:
                _logger.Warn("Elevation", $"Elevated relaunch failed ({result.NativeErrorCode}): {result.ErrorMessage}");
                StatusMessage = loc["Dialog.UacFailedStatus"];
                WindowRestoreRequested?.Invoke();
                break;
        }
    }

    public void LoadScheduleAndBackups()
    {
        var cfg = _scheduler.LoadConfig();
        SelectedScheduleInterval = cfg.Interval;
        ScheduleTimeOfDay = string.IsNullOrWhiteSpace(cfg.TimeOfDay) ? "10:00" : cfg.TimeOfDay;
        ScheduleShowNotifications = cfg.ShowNotifications;
        _scheduleIsRegistered = cfg.IsTaskRegistered;
        _scheduleRegisteredSummary = cfg.IsTaskRegistered ? $"{cfg.Interval} ({cfg.NextRunTime})" : string.Empty;
        ScheduleStatusText = cfg.IsTaskRegistered
            ? _scheduleRegisteredSummary
            : LocalizationService.Instance["Schedule.NotRegistered"];
        LastCheckSummary = _scheduler.LoadLastCheckSummary();

        var allBackups = _installer.ListDriverSnapshots()
            .Concat(_registryBackup.ListRegistrySnapshots())
            .OrderByDescending(b => b.Timestamp)
            .ToList();

        BackupHistory.Clear();
        foreach (var b in allBackups) BackupHistory.Add(b);
    }

    private void ApplyOemResult(OemVendorResult res)
    {
        OemResult = res;
        OemDrivers.Clear();
        foreach (var d in res.Drivers) OemDrivers.Add(d);
        GpuChipsetLinks.Clear();
        foreach (var g in res.GpuChipsetLinks) GpuChipsetLinks.Add(g);
    }

    private bool MatchesCurrentUpdateFilters(DriverUpdateRowViewModel row)
    {
        if (SelectedUpdateCategory != DriverHardwareCategory.All && row.Category != SelectedUpdateCategory)
            return false;

        bool matchesStatus = SelectedUpdateStatusKey switch
        {
            "Available" => row.Status == DriverComparisonStatus.UpdateAvailable,
            "UpToDate" => row.Status == DriverComparisonStatus.UpToDate,
            "InstalledNewer" => row.Status == DriverComparisonStatus.InstalledNewer,
            "AltBranch" => row.Status == DriverComparisonStatus.AltBranch,
            _ => true
        };
        if (!matchesStatus) return false;

        if (!string.IsNullOrWhiteSpace(UpdateSearchQuery))
        {
            return row.DeviceName.Contains(UpdateSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                   row.SourceBadge.Contains(UpdateSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                   row.HardwareIdSummary.Contains(UpdateSearchQuery, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private void ApplyUpdateFilter()
    {
        FilteredUpdateRows.Clear();
        foreach (var row in _allUpdateRows)
        {
            if (MatchesCurrentUpdateFilters(row))
                FilteredUpdateRows.Add(row);
        }
        RefreshUpdateSelectionSummary();
    }

    private void ApplyMsiFilter()
    {
        FilteredMsiDevices.Clear();
        foreach (var row in _allMsiRows)
        {
            if (!string.IsNullOrWhiteSpace(MsiSearchQuery))
            {
                bool hit = row.DeviceName.Contains(MsiSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           row.Category.Contains(MsiSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           row.VenDevText.Contains(MsiSearchQuery, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }
            FilteredMsiDevices.Add(row);
        }
    }

    private bool EnsureAdminOrPrompt(string reason, string? featureTitle = null)
    {
        if (IsElevated) return true;
        bool relaunch = KernDialogService.ShowElevationRequired(
            featureTitle ?? LocalizationService.Instance["Dialog.UacTitle"],
            reason);
        if (relaunch) RelaunchAsAdmin();
        return false;
    }

    #endregion
}

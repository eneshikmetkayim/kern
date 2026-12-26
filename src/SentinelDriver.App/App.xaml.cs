using System.Windows;
using System.Windows.Threading;
using SentinelDriver.App.Services;
using SentinelDriver.App.ViewModels;
using SentinelDriver.Core;
using SentinelDriver.Core.Services;
using Wpf.Ui.Appearance;

namespace SentinelDriver.App;

public partial class App : Application
{
    private UpdateCatalogService? _catalog;
    private UnifiedDriverScanService? _unifiedScan;
    private CabVerificationService? _cabVerifier;
    private OemVendorService? _oem;
    private DriverBackupService? _driverBackup;
    private LiveConsoleLogger? _consoleLogger;
    private BackgroundOperationQueue? _operationQueue;
    private DryRunLoopbackServer? _dryRunServer;
    private TrayService? _trayService;
    private AdaptiveRefreshRateService? _adaptiveHz;
    private DiagnosticLogger? _logger;
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _restoreEvent;
    private ManualResetEventSlim? _stopRestoreListener;

    private const string SingleInstanceMutexName = @"Local\KERN.SentinelDriver.GuiInstance";
    private const string RestoreSignalEventName = @"Local\KERN.SentinelDriver.RestoreSignal";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isMvVerifyGui = e.Args.Any(a => a.Equals("--mv-verify-gui", StringComparison.OrdinalIgnoreCase));
        bool bypassSingleInstance = isMvVerifyGui || e.Args.Any(a =>
            a.Equals("--elevated-relaunch", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--allow-multiple", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--verify-console-dryrun", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--auto-scan-local", StringComparison.OrdinalIgnoreCase)) || AdminHelper.IsElevated();

        if (!bypassSingleInstance)
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(RestoreSignalEventName, out var existingEvent))
                    {
                        using (existingEvent)
                            existingEvent.Set();
                    }
                }
                catch { }

                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }

            StartSingleInstanceRestoreListener();
        }

        // Register dynamic high-Hz Timeline.DesiredFrameRate coercion ONCE before any window/animation loads
        AdaptiveRefreshRateService.RegisterGlobalTimelineCoercion();

        string? mvVerifyDir = null;
        if (isMvVerifyGui)
        {
            int idx = Array.FindIndex(e.Args, a => a.Equals("--mv-verify-gui", StringComparison.OrdinalIgnoreCase));
            mvVerifyDir = idx >= 0 && idx + 1 < e.Args.Length
                ? e.Args[idx + 1]
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kern-mv-verify");
            System.IO.Directory.CreateDirectory(mvVerifyDir);
        }

        // In --mv-verify-gui mode, isolate settings in a temporary file so the user's real settings are NEVER mutated!
        var settingsService = isMvVerifyGui && !string.IsNullOrWhiteSpace(mvVerifyDir)
            ? new AppSettingsService(System.IO.Path.Combine(mvVerifyDir, "temp_mv_settings.json"))
            : new AppSettingsService();
        var initialSettings = settingsService.Load();

        // Initialize LocalizationService with active language ONLY (+ en-US fallback)
        LocalizationService.Instance.SetLanguage(initialSettings.LanguageCode);

        // Apply Theme (System / Dark / Light) with centralized KERN Mint Fluent accent (never overwritten by OS accent)
        ApplyAppTheme(initialSettings.ThemeMode);

        _logger = new DiagnosticLogger();
        _logger.Info("App", $"{AppBrand.DisplayTitleWithVersion} GUI starting (Lang={LocalizationService.Instance.ActiveCultureCode}, Nodes={initialSettings.ResolveEffectiveScanNodes()}).");

        // Global Error Capture (Never silent crash)
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        var inventory = new HardwareInventoryService();
        _catalog = new UpdateCatalogService(scanNodeCount: initialSettings.ResolveEffectiveScanNodes());
        _unifiedScan = new UnifiedDriverScanService(_catalog);
        _cabVerifier = new CabVerificationService(_catalog);
        var installer = new DriverInstallerService();
        var registryBackup = new RegistryBackupService();
        _oem = new OemVendorService();
        var msi = new MsiModeService(registryBackup);
        var inputLag = new InputLagTuningService(registryBackup);
        var scheduler = new SchedulerService();
        var feedbackService = new FeedbackBundleService();
        _driverBackup = new DriverBackupService();
        _consoleLogger = new LiveConsoleLogger();
        _operationQueue = new BackgroundOperationQueue(
            _consoleLogger,
            _driverBackup,
            _catalog,
            _cabVerifier,
            installer,
            maxConcurrentDownloads: initialSettings.ResolveMaxConcurrentDownloads());
        _trayService = new TrayService();

        _viewModel = new MainViewModel(
            inventory,
            _catalog,
            _unifiedScan,
            _cabVerifier,
            installer,
            registryBackup,
            _oem,
            msi,
            inputLag,
            scheduler,
            _trayService,
            _logger,
            feedbackService,
            settingsService,
            _driverBackup,
            _consoleLogger,
            _operationQueue);

        _viewModel.ThemeModeChanged += ApplyAppTheme;
        _viewModel.WindowRestoreRequested += RestoreMainWindowToForeground;

        _mainWindow = new MainWindow(_viewModel, _trayService, _logger);
        MainWindow = _mainWindow;

        // Always wire Toast & Tray activation restore BEFORE showing the window so clicking "Open" on ANY
        // KERN Toast (including minimized-to-tray or Test Notification) restores & activates MainWindow on the UI thread!
        _trayService.SetActivationHandler(
            onOpen: RestoreMainWindowToForeground,
            onActivated: _ => RestoreMainWindowToForeground());

        _adaptiveHz = new AdaptiveRefreshRateService();
        _adaptiveHz.DecisionChanged += decision => _viewModel.UpdateAdaptiveRefreshDecision(decision);
        _viewModel.FrameRateModeChanged += mode => _adaptiveHz.SetMode(mode);
        _adaptiveHz.AttachToWindow(_mainWindow, initialSettings.FrameRateMode);
        _viewModel.UpdateAdaptiveRefreshDecision(_adaptiveHz.RefreshNow(forceMonitorQuery: true));

        if (_viewModel.MinimizeToTray)
            EnsureTrayInitialized();

        _viewModel.MinimizeToTrayChanged += enabled =>
        {
            if (enabled) EnsureTrayInitialized();
            else _trayService?.ReleaseTrayIcon();
        };

        _mainWindow.Show();
        bool autoLocalScan = e.Args.Any(a => a.Equals("--auto-scan-local", StringComparison.OrdinalIgnoreCase));
        bool verifyConsoleDryRun = e.Args.Any(a => a.Equals("--verify-console-dryrun", StringComparison.OrdinalIgnoreCase));
        if (isMvVerifyGui && !string.IsNullOrWhiteSpace(mvVerifyDir))
        {
            // Hard 60s watchdog timer so automated verification can NEVER hang
            var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            watchdog.Tick += (_, _) =>
            {
                watchdog.Stop();
                _mainWindow?.PrepareForExplicitExit();
                Shutdown(2);
            };
            watchdog.Start();
            _ = MvGuiVerificationRunner.RunAsync(_mainWindow, _viewModel, _trayService, mvVerifyDir);
        }
        else if (verifyConsoleDryRun)
        {
            _ = _viewModel.InitializeAsync();
            StartSafeDryRunVerification();
        }
        else if (autoLocalScan)
            _ = _mainWindow.RunReadOnlyLocalScanWalkthroughAsync();
        else
            _ = _viewModel.InitializeAsync();
    }

    /// <summary>
    /// Strictly read-only local 127.0.0.1 loopback dry-run verification mode (--verify-console-dryrun):
    /// exercises real chunked HTTP downloads, speed/ETA, SHA-256 verification, sequential install lock,
    /// and live monospace console streaming without modifying any host driver or registry key.
    /// </summary>
    private void StartSafeDryRunVerification()
    {
        if (_operationQueue == null) return;
        _dryRunServer = new DryRunLoopbackServer(payloadBytes: 4 * 1024 * 1024, chunkDelayMs: 65);
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sentinel-driver-dryrun-dl");

        _operationQueue.EnqueueDryRunLoopbackJob(
            "Realtek PCIe GbE Family Controller (1168.21.902.2024)",
            "Microsoft Catalog",
            _dryRunServer.GetPackageUrl("rt640x64.cab") + "?bytes=3670016&delay=55",
            tempDir,
            simulatedInstallMs: 1200);

        _operationQueue.EnqueueDryRunLoopbackJob(
            "NVIDIA GeForce RTX 4070 Laptop GPU (621.47 GRD)",
            "NVIDIA Official",
            _dryRunServer.GetPackageUrl("nv_grd_621.47.bin") + "?bytes=6291456&delay=70",
            tempDir,
            simulatedInstallMs: 1400);

        _operationQueue.EnqueueDryRunLoopbackJob(
            "AMD Ryzen Chipset Platform (8.11.26.148)",
            "AMD Official",
            _dryRunServer.GetPackageUrl("amd_chipset_8.11.cab") + "?bytes=5242880&delay=75",
            tempDir,
            simulatedInstallMs: 1200);
    }

    public static void ApplyAppTheme(string themeMode)
    {
        BrandThemeService.ApplyThemeAndBrandAccent(themeMode);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error("UI", "Unhandled UI exception captured.", e.Exception);
        _viewModel?.SurfaceErrorBanner("Unexpected Error", e.Exception.Message);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            _logger?.Error("AppDomain", "Unhandled runtime exception captured.", ex);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger?.Error("TaskScheduler", "Unhandled background task exception captured.", e.Exception);
        Dispatcher.BeginInvoke(() =>
            _viewModel?.SurfaceErrorBanner("Background Task Error", e.Exception.GetBaseException().Message));
        e.SetObserved();
    }

    private void RestoreMainWindowToForeground()
    {
        WindowRestoreHelper.RestoreAndActivate(_mainWindow);
    }

    private void StartSingleInstanceRestoreListener()
    {
        try
        {
            _restoreEvent = new EventWaitHandle(false, EventResetMode.AutoReset, RestoreSignalEventName);
            _stopRestoreListener = new ManualResetEventSlim(false);
            var handles = new WaitHandle[] { _restoreEvent, _stopRestoreListener.WaitHandle };

            var listenerThread = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        int idx = WaitHandle.WaitAny(handles);
                        if (idx == 0)
                            RestoreMainWindowToForeground();
                        else
                            break;
                    }
                }
                catch { }
            })
            {
                IsBackground = true,
                Name = "KERN-RestoreSignalListener"
            };
            listenerThread.Start();
        }
        catch { }
    }

    private void EnsureTrayInitialized()
    {
        if (_trayService == null || _trayService.IsInitialized) return;

        _trayService.Initialize(
            onOpen: RestoreMainWindowToForeground,
            onCheckNow: async () =>
            {
                if (_viewModel != null)
                    await _viewModel.RunFullScanCommand.ExecuteAsync(null);
            },
            onExit: () =>
            {
                _mainWindow?.PrepareForExplicitExit();
                _dryRunServer?.Dispose();
                _operationQueue?.Dispose();
                _adaptiveHz?.Dispose();
                _trayService?.Dispose();
                Shutdown(0);
            });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        try { _stopRestoreListener?.Set(); } catch { }
        _restoreEvent?.Dispose();
        _stopRestoreListener?.Dispose();
        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        _dryRunServer?.Dispose();
        _operationQueue?.Dispose();
        _adaptiveHz?.Dispose();
        _trayService?.Dispose();
        _cabVerifier?.Dispose();
        _unifiedScan?.Dispose();
        _catalog?.Dispose();
        _oem?.Dispose();
        base.OnExit(e);
    }
}

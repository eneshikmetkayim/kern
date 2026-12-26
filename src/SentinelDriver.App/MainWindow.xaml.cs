using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SentinelDriver.App.Converters;
using SentinelDriver.App.Services;
using SentinelDriver.App.ViewModels;
using SentinelDriver.App.Views;
using SentinelDriver.Core.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using WpfButton = System.Windows.Controls.Button;

namespace SentinelDriver.App;

public partial class MainWindow : FluentWindow
{
    private const double ExpandedSidebarWidth = 250;
    private const double CollapsedSidebarWidth = 48;

    private readonly MainViewModel _viewModel;
    private readonly TrayService _trayService;
    private readonly DiagnosticLogger _logger;
    private readonly Dictionary<string, Func<UserControl>> _pageFactories;
    private readonly Dictionary<string, UserControl> _loadedPages = new();
    private readonly Dictionary<string, WpfButton> _navButtons;
    private readonly FrameworkElement[] _sidebarLabelElements;
    private readonly IdleTimerGate _timerGate;
    private bool _isExplicitExiting;

    public void PrepareForExplicitExit() => _isExplicitExiting = true;

    public MainWindow(MainViewModel viewModel, TrayService trayService, DiagnosticLogger logger)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _trayService = trayService;
        _logger = logger;
        DataContext = _viewModel;

        if (_viewModel.ThemeMode.Equals("System", StringComparison.OrdinalIgnoreCase))
            SystemThemeWatcher.Watch(this, ResolveBackdrop(_viewModel.BackdropMode), updateAccents: false);

        // True lazy page factories: unused views are NEVER allocated at startup
        _pageFactories = new Dictionary<string, Func<UserControl>>
        {
            ["Dashboard"] = () => new DashboardView { DataContext = _viewModel },
            ["Updates"] = () => new UpdatesView { DataContext = _viewModel },
            ["Missing"] = () => new MissingDevicesView { DataContext = _viewModel },
            ["Oem"] = () => new OemSourcesView { DataContext = _viewModel },
            ["Tuning"] = () => new TuningView { DataContext = _viewModel },
            ["Backup"] = () => new BackupRestoreView { DataContext = _viewModel },
            ["Console"] = () => new ConsoleView { DataContext = _viewModel },
            ["Schedule"] = () => new ScheduleBackupView { DataContext = _viewModel },
            ["Wizard"] = () => new WizardView { DataContext = _viewModel },
            ["Feedback"] = () => new FeedbackView { DataContext = _viewModel },
            ["Settings"] = () => new SettingsView { DataContext = _viewModel }
        };

        _navButtons = new Dictionary<string, WpfButton>
        {
            ["Dashboard"] = NavBtn_Dashboard,
            ["Updates"] = NavBtn_Updates,
            ["Missing"] = NavBtn_Missing,
            ["Oem"] = NavBtn_Oem,
            ["Tuning"] = NavBtn_Tuning,
            ["Backup"] = NavBtn_Backup,
            ["Console"] = NavBtn_Console,
            ["Schedule"] = NavBtn_Schedule,
            ["Wizard"] = NavBtn_Wizard,
            ["Feedback"] = NavBtn_Feedback,
            ["Settings"] = NavBtn_Settings
        };

        _sidebarLabelElements = new FrameworkElement[]
        {
            Lbl_Dashboard, Lbl_Updates, Lbl_Missing, Lbl_Oem, Lbl_Tuning,
            Lbl_Backup, Lbl_Console, Lbl_Schedule, Lbl_Wizard, Lbl_Feedback, Lbl_Settings
        };

        // Event-driven refresh ONLY on page entry (ZERO background polling timers -> 0.000% idle CPU on every page!)
        _timerGate = new IdleTimerGate(
            allowedPageKey: "Tuning",
            startTimer: () => _viewModel.RefreshTimerResolutionQuiet(),
            stopTimer: () => { });

        _viewModel.NavigationRequested += SwitchPage;
        _viewModel.BackdropModeChanged += ApplyBackdropMode;
        _viewModel.ThemeModeChanged += _ => ApplyBackdropMode(_viewModel.BackdropMode);
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.FilteredConsoleLogs.CollectionChanged += DrawerConsoleLogs_CollectionChanged;

        StateChanged += MainWindow_StateChanged;
        IsVisibleChanged += MainWindow_IsVisibleChanged;
        Loaded += (_, _) => PositionActiveIndicator(animate: false);

        ApplySidebarState(animate: false);
        ApplyBackdropMode(_viewModel.BackdropMode);
        SwitchPage("Dashboard", animateTransition: false);
    }

    private bool AnimationsEnabled => _viewModel.AnimationMode switch
    {
        "Reduced" => false,
        "Full" => true,
        _ => SystemParameters.ClientAreaAnimation
    };

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsSidebarCollapsed))
            ApplySidebarState(animate: true);
        else if (e.PropertyName == nameof(MainViewModel.IsConsoleDrawerOpen))
            ApplyConsoleDrawerState(animate: true);
    }

    private void DrawerConsoleLogs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel.IsConsoleDrawerOpen && _viewModel.ConsoleAutoScroll && DrawerConsoleListBox.Items.Count > 0)
            DrawerConsoleListBox.ScrollIntoView(DrawerConsoleListBox.Items[^1]);
    }

    private void ApplyConsoleDrawerState(bool animate)
    {
        double targetHeight = _viewModel.IsConsoleDrawerOpen ? 210.0 : 0.0;
        if (!animate || !AnimationsEnabled)
        {
            ConsoleDrawerHost.BeginAnimation(HeightProperty, null);
            ConsoleDrawerHost.Height = targetHeight;
            return;
        }

        var anim = new DoubleAnimation
        {
            To = targetHeight,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        anim.Completed += (_, _) =>
        {
            ConsoleDrawerHost.BeginAnimation(HeightProperty, null);
            ConsoleDrawerHost.Height = targetHeight;
        };
        ConsoleDrawerHost.BeginAnimation(HeightProperty, anim);
    }

    /// <summary>
    /// Smooth authentic Windows 11 Fluent 2 Sidebar Collapse/Expand animation (220ms CubicEase EaseOut)
    /// with synchronized label opacity fade — strictly finite, 0.000% idle CPU after completion.
    /// </summary>
    private void ApplySidebarState(bool animate)
    {
        bool collapsed = _viewModel.IsSidebarCollapsed;
        double targetWidth = collapsed ? CollapsedSidebarWidth : ExpandedSidebarWidth;
        double targetOpacity = collapsed ? 0.0 : 1.0;

        if (!animate || !AnimationsEnabled)
        {
            SidebarContainer.BeginAnimation(WidthProperty, null);
            SidebarContainer.Width = targetWidth;
            foreach (var lbl in _sidebarLabelElements)
            {
                lbl.BeginAnimation(OpacityProperty, null);
                lbl.Opacity = targetOpacity;
                lbl.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            }
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (!collapsed)
        {
            foreach (var lbl in _sidebarLabelElements)
                lbl.Visibility = Visibility.Visible;
        }

        var widthAnim = new DoubleAnimation
        {
            To = targetWidth,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        widthAnim.Completed += (_, _) =>
        {
            SidebarContainer.BeginAnimation(WidthProperty, null);
            SidebarContainer.Width = targetWidth;
            if (collapsed)
            {
                foreach (var lbl in _sidebarLabelElements)
                    lbl.Visibility = Visibility.Collapsed;
            }
        };
        SidebarContainer.BeginAnimation(WidthProperty, widthAnim);

        var fadeDuration = TimeSpan.FromMilliseconds(collapsed ? 110 : 180);
        foreach (var lbl in _sidebarLabelElements)
        {
            var opAnim = new DoubleAnimation
            {
                To = targetOpacity,
                Duration = fadeDuration,
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            opAnim.Completed += (_, _) =>
            {
                lbl.BeginAnimation(OpacityProperty, null);
                lbl.Opacity = targetOpacity;
            };
            lbl.BeginAnimation(OpacityProperty, opAnim);
        }
    }

    /// <summary>
    /// Smoothly glides the 3px System Accent active indicator pill vertically to the active sidebar item.
    /// </summary>
    private void PositionActiveIndicator(bool animate)
    {
        if (!_navButtons.TryGetValue(_viewModel.ActivePageKey, out var activeBtn) || !activeBtn.IsLoaded)
            return;

        try
        {
            var pt = activeBtn.TranslatePoint(new Point(0, (activeBtn.ActualHeight - ActiveIndicatorPill.Height) / 2.0), SidebarRootGrid);
            double targetY = Math.Max(0, pt.Y);

            if (!animate || !AnimationsEnabled)
            {
                ActiveIndicatorTransform.BeginAnimation(TranslateTransform.YProperty, null);
                ActiveIndicatorTransform.Y = targetY;
                return;
            }

            var glide = new DoubleAnimation
            {
                To = targetY,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            };
            glide.Completed += (_, _) =>
            {
                ActiveIndicatorTransform.BeginAnimation(TranslateTransform.YProperty, null);
                ActiveIndicatorTransform.Y = targetY;
            };
            ActiveIndicatorTransform.BeginAnimation(TranslateTransform.YProperty, glide);
        }
        catch { }
    }

    private void AnimatePageEntrance()
    {
        if (!AnimationsEnabled)
        {
            PageTransitionTransform.BeginAnimation(TranslateTransform.YProperty, null);
            PageTransitionTransform.Y = 0;
            PageHost.BeginAnimation(OpacityProperty, null);
            PageHost.Opacity = 1;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation
        {
            From = 16,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        slide.Completed += (_, _) =>
        {
            PageTransitionTransform.BeginAnimation(TranslateTransform.YProperty, null);
            PageTransitionTransform.Y = 0;
        };

        var fade = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        fade.Completed += (_, _) =>
        {
            PageHost.BeginAnimation(OpacityProperty, null);
            PageHost.Opacity = 1.0;
        };

        PageTransitionTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        PageHost.BeginAnimation(OpacityProperty, fade);
    }

    private static WindowBackdropType ResolveBackdrop(string mode) => mode switch
    {
        "Acrylic" => WindowBackdropType.Acrylic,
        "MicaAlt" => WindowBackdropType.Tabbed,
        _ => WindowBackdropType.Mica
    };

    private void ApplyBackdropMode(string mode)
    {
        try
        {
            WindowBackdropType = ResolveBackdrop(mode);
        }
        catch (Exception ex)
        {
            _logger.Warn("Backdrop", $"Backdrop apply warning ({mode}): {ex.Message}");
        }
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string key)
            SwitchPage(key, animateTransition: true);
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) => _viewModel.ToggleSidebar();

    public void SwitchPage(string key) => SwitchPage(key, animateTransition: true);

    public void SwitchPage(string key, bool animateTransition)
    {
        if (!_pageFactories.TryGetValue(key, out var factory))
            return;

        if (!_loadedPages.TryGetValue(key, out var page))
        {
            page = factory();
            _loadedPages[key] = page;
        }

        PageHost.Content = page;
        _viewModel.ActivePageKey = key;
        _viewModel.RefreshActivePageTitle();

        foreach (var (btnKey, btn) in _navButtons)
            NavProperties.SetIsActive(btn, btnKey.Equals(key, StringComparison.OrdinalIgnoreCase));

        PositionActiveIndicator(animate: animateTransition);
        if (animateTransition) AnimatePageEntrance();

        _timerGate.SetPage(key);
        _ = _viewModel.EnsurePageLoadedAsync(key);
    }

    public async Task RunReadOnlyLocalScanWalkthroughAsync()
    {
        await _viewModel.InitializeAsync();
        await _viewModel.RefreshHardwareAndTuningAsync();
        foreach (var key in new[] { "Updates", "Missing", "Oem", "Tuning", "Schedule", "Wizard", "Feedback", "Settings", "Dashboard" })
        {
            SwitchPage(key);
            await Task.Delay(220);
        }
        if (_viewModel.EnableIdleWorkingSetTrim)
            MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsCommandPaletteOpen)
        {
            _viewModel.CloseCommandPalette();
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.K)
            {
                if (_viewModel.IsCommandPaletteOpen)
                {
                    _viewModel.CloseCommandPalette();
                }
                else
                {
                    _viewModel.OpenCommandPalette();
                    Dispatcher.BeginInvoke(() =>
                    {
                        CommandPaletteSearchBox.Focus();
                        CommandPaletteSearchBox.SelectAll();
                    }, DispatcherPriority.Input);
                }
                e.Handled = true;
            }
            else if (e.Key == Key.B)
            {
                _viewModel.ToggleSidebar();
                e.Handled = true;
            }
            else if (e.Key == Key.Oem3)
            {
                _viewModel.ToggleConsoleDrawer();
                e.Handled = true;
            }
        }
    }

    private void CommandPaletteBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _viewModel.CloseCommandPalette();
    }

    private void CommandPaletteCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void CommandPaletteSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _viewModel.CloseCommandPalette();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && CommandPaletteList.Items.Count > 0)
        {
            int next = Math.Min(CommandPaletteList.Items.Count - 1, CommandPaletteList.SelectedIndex + 1);
            CommandPaletteList.SelectedIndex = next < 0 ? 0 : next;
            CommandPaletteList.ScrollIntoView(CommandPaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && CommandPaletteList.Items.Count > 0)
        {
            int prev = Math.Max(0, CommandPaletteList.SelectedIndex - 1);
            CommandPaletteList.SelectedIndex = prev;
            CommandPaletteList.ScrollIntoView(CommandPaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            _viewModel.ExecutePaletteItem(_viewModel.SelectedPaletteItem);
            e.Handled = true;
        }
    }

    private void CommandPaletteList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.ExecutePaletteItem(_viewModel.SelectedPaletteItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CloseCommandPalette();
            e.Handled = true;
        }
    }

    private void CommandPaletteList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.SelectedPaletteItem != null)
            _viewModel.ExecutePaletteItem(_viewModel.SelectedPaletteItem);
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        bool minimized = WindowState == WindowState.Minimized;
        _timerGate.SetWindowState(IsVisible, minimized);
        if (minimized && _viewModel.EnableIdleWorkingSetTrim)
            MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
    }

    private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        bool visible = IsVisible;
        _timerGate.SetWindowState(visible, WindowState == WindowState.Minimized);
        if (!visible && _viewModel.EnableIdleWorkingSetTrim)
            MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExiting && _viewModel.MinimizeToTray && !Application.Current.Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            _timerGate.SetWindowState(isVisible: false, isMinimized: true);
            ShowInTaskbar = false;
            Hide();
            if (_viewModel.EnableIdleWorkingSetTrim)
                MemoryTrimService.TrimWorkingSet(aggressiveCompact: true);
            _trayService.ShowNotification(SentinelDriver.Core.AppBrand.DisplayName, LocalizationService.Instance["Settings.TrayTitle"]);
            return;
        }

        if (!_isExplicitExiting && _viewModel.HasActiveOrQueuedJobs && !Application.Current.Dispatcher.HasShutdownStarted)
        {
            bool confirmed = KernDialogService.ShowWarning(
                LocalizationService.Instance["Console.CloseConfirmTitle"],
                LocalizationService.Instance["Console.CloseConfirmMsg"]);
            if (!confirmed)
            {
                e.Cancel = true;
                return;
            }
            _viewModel.CancelAllQueueJobs();
        }

        _timerGate.Dispose();
        base.OnClosing(e);
        if (!Application.Current.Dispatcher.HasShutdownStarted)
            Application.Current.Shutdown(0);
    }
}

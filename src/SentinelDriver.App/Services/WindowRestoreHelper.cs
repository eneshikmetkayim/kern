using System.Windows;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.Services;

/// <summary>
/// Bulletproof Windows 11 WPF window restore &amp; foreground handoff helper.
/// Safely marshals onto the UI Dispatcher when invoked from WinRT Toast background threads,
/// WinForms NotifyIcon callbacks, or cross-process restore signals.
/// </summary>
public static class WindowRestoreHelper
{
    private sealed class WpfWindowAdapter : IRestorableWindow
    {
        private readonly Window _window;
        public WpfWindowAdapter(Window window) => _window = window;

        public bool IsVisible => _window.IsVisible;
        public bool ShowInTaskbar
        {
            get => _window.ShowInTaskbar;
            set => _window.ShowInTaskbar = value;
        }
        public RestorableWindowState State
        {
            get => _window.WindowState switch
            {
                WindowState.Minimized => RestorableWindowState.Minimized,
                WindowState.Maximized => RestorableWindowState.Maximized,
                _ => RestorableWindowState.Normal
            };
            set => _window.WindowState = value switch
            {
                RestorableWindowState.Minimized => WindowState.Minimized,
                RestorableWindowState.Maximized => WindowState.Maximized,
                _ => WindowState.Normal
            };
        }
        public bool Topmost
        {
            get => _window.Topmost;
            set => _window.Topmost = value;
        }
        public void Show() => _window.Show();
        public bool Activate() => _window.Activate();
        public bool Focus() => _window.Focus();
    }

    public static void RestoreAndActivate(Window? window)
    {
        if (window == null) return;

        void DoRestore()
        {
            if (Application.Current?.Dispatcher?.HasShutdownStarted == true)
                return;
            WindowRestorePolicy.RestoreAndActivate(new WpfWindowAdapter(window));
        }

        if (window.Dispatcher != null && !window.Dispatcher.CheckAccess())
        {
            if (!window.Dispatcher.HasShutdownStarted)
                window.Dispatcher.BeginInvoke(DoRestore);
        }
        else
        {
            DoRestore();
        }
    }
}

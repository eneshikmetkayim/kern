namespace SentinelDriver.Core.Services;

public enum RestorableWindowState
{
    Normal = 0,
    Minimized = 1,
    Maximized = 2
}

/// <summary>
/// Pure testable abstraction over desktop window restore/foreground state transitions.
/// </summary>
public interface IRestorableWindow
{
    bool IsVisible { get; }
    bool ShowInTaskbar { get; set; }
    RestorableWindowState State { get; set; }
    bool Topmost { get; set; }
    void Show();
    bool Activate();
    bool Focus();
}

/// <summary>
/// Deterministic restore-to-foreground sequence shared by Tray double-click/click/menu,
/// WinRT Toast activation ("Open" button &amp; body tap), fallback balloon clicks, UAC cancel,
/// and single-instance restore signals.
/// </summary>
public static class WindowRestorePolicy
{
    public static void RestoreAndActivate(IRestorableWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.ShowInTaskbar = true;
        if (!window.IsVisible)
            window.Show();
        if (window.State == RestorableWindowState.Minimized)
            window.State = RestorableWindowState.Normal;

        window.Activate();

        // Reliable Windows foreground handoff when triggered from Action Center Toast or Tray thread
        bool previousTopmost = window.Topmost;
        window.Topmost = true;
        window.Topmost = previousTopmost;
        window.Focus();
    }
}

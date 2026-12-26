namespace SentinelDriver.Core.Services;

/// <summary>
/// Deterministic lifecycle gate for any live UI polling timer (such as Timer Resolution on Input Lag page).
/// Guarantees ZERO polling while on other pages, minimized, hidden to tray, or disposed.
/// </summary>
public sealed class IdleTimerGate
{
    private readonly string _allowedPageKey;
    private readonly Action _startTimer;
    private readonly Action _stopTimer;

    public string CurrentPageKey { get; private set; } = "Dashboard";
    public bool IsWindowVisible { get; private set; } = true;
    public bool IsWindowMinimized { get; private set; }
    public bool IsDisposed { get; private set; }
    public bool IsRunning { get; private set; }

    public IdleTimerGate(string allowedPageKey, Action startTimer, Action stopTimer)
    {
        _allowedPageKey = allowedPageKey;
        _startTimer = startTimer;
        _stopTimer = stopTimer;
    }

    public bool ShouldBeRunning =>
        !IsDisposed &&
        IsWindowVisible &&
        !IsWindowMinimized &&
        string.Equals(CurrentPageKey, _allowedPageKey, StringComparison.OrdinalIgnoreCase);

    public void SetPage(string pageKey)
    {
        CurrentPageKey = pageKey ?? string.Empty;
        Reconcile();
    }

    public void SetWindowState(bool isVisible, bool isMinimized)
    {
        IsWindowVisible = isVisible;
        IsWindowMinimized = isMinimized;
        Reconcile();
    }

    public void Dispose()
    {
        IsDisposed = true;
        Reconcile();
    }

    private void Reconcile()
    {
        bool target = ShouldBeRunning;
        if (target == IsRunning) return;
        IsRunning = target;
        if (target) _startTimer();
        else _stopTimer();
    }
}

using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class ResourceAndLifecycleTests
{
    [Fact]
    public void ScheduleConfig_MinimizeToTrayDefaultsToFalse_ForZeroIdleBackgroundFootprint()
    {
        var config = new ScheduleConfig();
        Assert.False(config.MinimizeToTray);
        Assert.Equal(ScheduleInterval.Disabled, config.Interval);
    }

    [Fact]
    public void IdleTimerGate_PollsOnlyOnAllowedPageWhenVisibleAndNotMinimized()
    {
        int starts = 0;
        int stops = 0;
        var gate = new IdleTimerGate("Tuning", () => starts++, () => stops++);

        // Default page is Dashboard -> never starts
        Assert.False(gate.IsRunning);
        Assert.Equal(0, starts);

        // Navigating across non-Tuning pages keeps timer completely stopped
        gate.SetPage("Updates");
        gate.SetPage("Missing");
        gate.SetPage("Oem");
        gate.SetPage("Schedule");
        Assert.False(gate.IsRunning);
        Assert.Equal(0, starts);

        // Entering Tuning while visible and not minimized starts timer
        gate.SetPage("Tuning");
        Assert.True(gate.IsRunning);
        Assert.Equal(1, starts);
        Assert.Equal(0, stops);

        // Minimizing stops timer immediately
        gate.SetWindowState(isVisible: true, isMinimized: true);
        Assert.False(gate.IsRunning);
        Assert.Equal(1, stops);

        // Restoring while still on Tuning resumes timer
        gate.SetWindowState(isVisible: true, isMinimized: false);
        Assert.True(gate.IsRunning);
        Assert.Equal(2, starts);

        // Hiding (tray) stops timer immediately
        gate.SetWindowState(isVisible: false, isMinimized: false);
        Assert.False(gate.IsRunning);
        Assert.Equal(2, stops);

        // Showing again resumes, then navigating away stops immediately
        gate.SetWindowState(isVisible: true, isMinimized: false);
        Assert.True(gate.IsRunning);
        gate.SetPage("Dashboard");
        Assert.False(gate.IsRunning);
        Assert.Equal(3, stops);

        // Disposing prevents any future restart
        gate.SetPage("Tuning");
        Assert.True(gate.IsRunning);
        gate.Dispose();
        Assert.False(gate.IsRunning);
        int startsAfterDispose = starts;
        gate.SetPage("Tuning");
        gate.SetWindowState(isVisible: true, isMinimized: false);
        Assert.False(gate.IsRunning);
        Assert.Equal(startsAfterDispose, starts);
    }

    [Fact]
    public void CoreServices_DisposeAndTrimMemoryCleanly()
    {
        using var catalog = new UpdateCatalogService();
        using var cab = new CabVerificationService(catalog);
        using var oem = new OemVendorService();

        catalog.ClearTransientCache();
        MemoryTrimService.TrimWorkingSet(aggressiveCompact: false);

        Assert.NotEmpty(oem.SupportedVendors);
    }
}

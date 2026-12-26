using System.Diagnostics;
using System.Security.Principal;

namespace SentinelDriver.Core;

public static class SentinelPaths
{
    public static string BaseDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SentinelDriver");

    public static string DriverBackupsDir => Path.Combine(BaseDataDir, "Backups", "Drivers");
    public static string RegistryBackupsDir => Path.Combine(BaseDataDir, "Backups", "Registry");
    public static string DownloadCacheDir => Path.Combine(BaseDataDir, "Cache");
    public static string ScheduleConfigPath => Path.Combine(BaseDataDir, "schedule_config.json");
    public static string LastCheckPath => Path.Combine(BaseDataDir, "last_check.json");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(BaseDataDir);
        Directory.CreateDirectory(DriverBackupsDir);
        Directory.CreateDirectory(RegistryBackupsDir);
        Directory.CreateDirectory(DownloadCacheDir);
    }
}

public static class AdminHelper
{
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool RelaunchAsAdministrator(string? arguments = null)
    {
        var result = Services.ElevationRelaunchService.Default.TryRelaunchAsAdministrator(
            shutdownCurrentProcess: null,
            arguments: arguments);
        return result.DidLaunch;
    }
}

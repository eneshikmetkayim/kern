using System.Text.Json;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed record AppSettings
{
    // Language & Region
    public string LanguageCode { get; init; } = "auto"; // "auto" or BCP-47 e.g. "tr-TR", "en-US", "ar-SA"

    // Appearance
    public string ThemeMode { get; init; } = "System";       // "System", "Dark", "Light"
    public string BackdropMode { get; init; } = "Mica";      // "Mica", "MicaAlt", "Acrylic"
    public string AnimationMode { get; init; } = "System";   // "System", "Full", "Reduced"
    public string FrameRateMode { get; init; } = "Adaptive"; // "Adaptive", "Native", "PowerSaver60"
    public bool IsSidebarCollapsed { get; init; } = false;
    public bool WizardBannerDismissed { get; init; } = false;

    // Scan Engine & Official Sources
    public string ScanNodeSetting { get; init; } = "Auto";   // "Auto", "4", "6", "8", "12", "16"
    public bool EnableNvidiaSource { get; init; } = true;
    public bool EnableAmdSource { get; init; } = true;
    public bool EnableIntelSource { get; init; } = true;
    public bool EnableCatalogSource { get; init; } = true;
    public bool EnableOemSource { get; init; } = true;
    public string NvidiaBranch { get; init; } = "GameReady"; // "GameReady" or "Studio"

    // Resources & Background (0 MB RAM when closed by default!)
    public bool MinimizeToTray { get; init; } = false;
    public bool EnableIdleWorkingSetTrim { get; init; } = true;

    // Backup & Background Download Queue (v3)
    public string CustomBackupRootDir { get; init; } = "";
    public bool AutoBackupBeforeInstall { get; init; } = true;
    public bool AutoCleanSupersededAfterUpdate { get; init; } = false;
    public int MaxConcurrentDownloads { get; init; } = 3;

    // Missing / Compatibility Ignored Devices (persisted InstanceIds)
    public List<string> IgnoredDeviceIds { get; init; } = new();

    // Customizable Alerts & Notifications Preferences
    public NotificationPreferences Notifications { get; init; } = new();

    public int ResolveEffectiveScanNodes()
    {
        if (int.TryParse(ScanNodeSetting, out int parsed) && parsed >= 2 && parsed <= 32)
            return parsed;

        // Auto: scales cleanly with host cores (default 8–12 nodes)
        return Math.Clamp(Environment.ProcessorCount, 8, 12);
    }

    public string ResolveBackupRootDir()
    {
        if (!string.IsNullOrWhiteSpace(CustomBackupRootDir))
            return CustomBackupRootDir.Trim();
        return SentinelPaths.DriverBackupsDir;
    }

    public int ResolveMaxConcurrentDownloads() => Math.Clamp(MaxConcurrentDownloads, 1, 4);
}

public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public AppSettingsService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? Path.Combine(SentinelPaths.BaseDataDir, "app_settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath));
                if (loaded != null)
                {
                    return loaded with
                    {
                        IgnoredDeviceIds = loaded.IgnoredDeviceIds ?? new List<string>(),
                        Notifications = (loaded.Notifications ?? new NotificationPreferences()).Normalize()
                    };
                }
            }
        }
        catch { }

        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }
}

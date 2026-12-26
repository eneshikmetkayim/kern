using System.Text.Json;

namespace SentinelDriver.Core.Services;

public sealed record UiPreferences
{
    public bool IsSidebarCollapsed { get; init; } = false;
    public string BackdropMode { get; init; } = "Mica"; // "Mica" or "Acrylic"
    public bool WizardBannerDismissed { get; init; } = false;
}

public sealed class UiPreferencesService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _prefsPath;

    public UiPreferencesService(string? prefsPath = null)
    {
        _prefsPath = prefsPath ?? Path.Combine(SentinelPaths.BaseDataDir, "ui_prefs.json");
    }

    public UiPreferences Load()
    {
        try
        {
            if (File.Exists(_prefsPath))
            {
                var loaded = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(_prefsPath));
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new UiPreferences();
    }

    public void Save(UiPreferences prefs)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_prefsPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_prefsPath, JsonSerializer.Serialize(prefs, JsonOpts));
        }
        catch { }
    }
}

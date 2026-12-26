using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Pure, deterministic policy engine that calculates the optimal WPF animation frame rate
/// from monitor Hz, DirectX render tier, Windows animation settings, power state, and user preference.
/// Zero UI thread timers or polling loops required.
/// </summary>
public static class AdaptiveFrameRatePolicy
{
    public const int MinFps = 60;
    public const int MaxFps = 240;
    public const int BatteryCapFps = 120;

    public static AdaptiveFrameRateMode ParseMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return AdaptiveFrameRateMode.Adaptive;
        return mode.Trim().ToLowerInvariant() switch
        {
            "native" => AdaptiveFrameRateMode.Native,
            "powersaver60" or "60hz" or "60" => AdaptiveFrameRateMode.PowerSaver60,
            _ => AdaptiveFrameRateMode.Adaptive
        };
    }

    public static AdaptiveFrameRateDecision Evaluate(
        int monitorHz,
        int renderTier,
        bool animationsEnabled,
        bool onBattery,
        bool batterySaverActive,
        AdaptiveFrameRateMode mode = AdaptiveFrameRateMode.Adaptive)
    {
        int clampedMonitorHz = monitorHz <= 0 ? MinFps : Math.Clamp(monitorHz, MinFps, MaxFps);
        int normalizedTier = Math.Clamp(renderTier, 0, 2);

        int targetFps;
        if (!animationsEnabled)
        {
            targetFps = MinFps;
        }
        else if (normalizedTier == 0)
        {
            // Software rendering fallback: never waste CPU rasterizing > 60 FPS
            targetFps = MinFps;
        }
        else if (mode == AdaptiveFrameRateMode.PowerSaver60)
        {
            targetFps = MinFps;
        }
        else if (mode == AdaptiveFrameRateMode.Native)
        {
            targetFps = clampedMonitorHz;
        }
        else
        {
            // Adaptive (Recommended): full native Hz on AC, capped at 120Hz on battery, 60Hz in Battery Saver
            if (batterySaverActive)
                targetFps = MinFps;
            else if (onBattery && clampedMonitorHz > BatteryCapFps)
                targetFps = BatteryCapFps;
            else
                targetFps = clampedMonitorHz;
        }

        string tierLabel = normalizedTier switch
        {
            2 => "Donanım İvmeli (Tier 2)",
            1 => "Kısmi Donanım İvmeli (Tier 1)",
            _ => "Yazılım Render (Tier 0)"
        };

        string modeLabel = mode switch
        {
            AdaptiveFrameRateMode.Native => "Yerel Hz",
            AdaptiveFrameRateMode.PowerSaver60 => "60 Hz Tasarruf",
            _ => batterySaverActive ? "Adaptif (Pil Tasarrufu)" : (onBattery ? "Adaptif (Pil)" : "Adaptif")
        };

        string summary = $"{targetFps} Hz (Ekran: {clampedMonitorHz} Hz) · {tierLabel} · {modeLabel}";

        return new AdaptiveFrameRateDecision
        {
            TargetFps = targetFps,
            MonitorHz = clampedMonitorHz,
            RenderTier = normalizedTier,
            AnimationsEnabled = animationsEnabled,
            OnBattery = onBattery,
            BatterySaverActive = batterySaverActive,
            Mode = mode,
            RenderModeLabel = summary
        };
    }
}

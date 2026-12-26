using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace SentinelDriver.App.Services;

/// <summary>
/// Centralized KERN Fluent Design 2 Theme &amp; Accent Manager.
/// Integrates KERN Mint (#13D9A5) cleanly into WPF-UI's semantic resource dictionary
/// while guaranteeing WCAG 2.1 AA/AAA foreground contrast in both Dark and Light themes
/// and preserving semantic status colors (success/warning/error/info).
/// </summary>
public static class BrandThemeService
{
    private static bool _hooked;
    private static bool _isApplying;
    private static ApplicationTheme? _lastAppliedTheme;

    // Dark Theme KERN Mint tokens (WCAG AAA 10.17:1 with #111318 foreground; 8.92:1 vs dark Mica)
    public static readonly Color DarkAccentPrimary = Color.FromRgb(0x13, 0xD9, 0xA5);
    public static readonly Color DarkAccentHover = Color.FromRgb(0x2C, 0xE3, 0xB3);
    public static readonly Color DarkAccentPressed = Color.FromRgb(0x0F, 0xB8, 0x8B);
    public static readonly Color DarkTextOnAccent = Color.FromRgb(0x11, 0x13, 0x18);
    public static readonly Color DarkTextOnAccentSecondary = Color.FromRgb(0x24, 0x26, 0x2B);
    public static readonly Color DarkAccentText = Color.FromRgb(0x2C, 0xE3, 0xB3);

    // Light Theme accessible Deep Mint tokens (WCAG AA >= 5.05:1 with #FFFFFF text & on #F3F4F5)
    public static readonly Color LightAccentPrimary = Color.FromRgb(0x0A, 0x7E, 0x60);
    public static readonly Color LightAccentHover = Color.FromRgb(0x08, 0x6D, 0x52);
    public static readonly Color LightAccentPressed = Color.FromRgb(0x06, 0x5C, 0x45);
    public static readonly Color LightTextOnAccent = Color.FromRgb(0xFF, 0xFF, 0xFF);
    public static readonly Color LightTextOnAccentSecondary = Color.FromRgb(0xF3, 0xF4, 0xF5);
    public static readonly Color LightAccentText = Color.FromRgb(0x08, 0x6D, 0x52);

    public static void EnsureThemeChangeHook()
    {
        if (_hooked) return;
        _hooked = true;
        ApplicationThemeManager.Changed += (theme, _) =>
        {
            if (_isApplying) return;
            var normalized = theme == ApplicationTheme.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;
            if (_lastAppliedTheme == normalized) return;
            ApplyKernAccentResources(normalized);
        };
    }

    public static void ApplyThemeAndBrandAccent(string themeMode)
    {
        EnsureThemeChangeHook();
        _isApplying = true;
        try
        {
            if (SystemParameters.HighContrast || themeMode.Equals("HighContrast", StringComparison.OrdinalIgnoreCase))
            {
                ApplicationThemeManager.Apply(ApplicationTheme.HighContrast, Wpf.Ui.Controls.WindowBackdropType.None, updateAccent: false);
                ApplyHighContrastResources();
                return;
            }

            ApplicationTheme resolved;
            switch (themeMode)
            {
                case "Dark":
                    ApplicationThemeManager.Apply(ApplicationTheme.Dark, Wpf.Ui.Controls.WindowBackdropType.None, updateAccent: false);
                    resolved = ApplicationTheme.Dark;
                    break;
                case "Light":
                    ApplicationThemeManager.Apply(ApplicationTheme.Light, Wpf.Ui.Controls.WindowBackdropType.None, updateAccent: false);
                    resolved = ApplicationTheme.Light;
                    break;
                default:
                    ApplicationThemeManager.ApplySystemTheme(updateAccent: false);
                    resolved = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Light
                        ? ApplicationTheme.Light
                        : ApplicationTheme.Dark;
                    break;
            }

            ApplyKernAccentResources(resolved);
        }
        finally
        {
            _isApplying = false;
        }
    }

    /// <summary>
    /// High-Contrast accessibility override: binds every KERN accent, button, text, and semantic brush
    /// to live Windows SystemColors so text/surfaces remain 100% readable in every Windows High Contrast theme.
    /// </summary>
    public static void ApplyHighContrastResources()
    {
        bool prev = _isApplying;
        _isApplying = true;
        try
        {
            _lastAppliedTheme = ApplicationTheme.HighContrast;
            var res = Application.Current?.Resources;
            if (res == null) return;

            var highlight = SystemColors.HighlightColor;
            var highlightText = SystemColors.HighlightTextColor;
            var windowText = SystemColors.WindowTextColor;
            var windowBg = SystemColors.WindowColor;

            SetColorAndBrush(res, "SystemAccentColor", "SystemAccentColorBrush", highlight);
            SetColorAndBrush(res, "SystemAccentColorPrimary", "SystemAccentColorPrimaryBrush", highlight);
            SetColorAndBrush(res, "SystemAccentColorSecondary", "SystemAccentColorSecondaryBrush", highlight);
            SetColorAndBrush(res, "SystemAccentColorTertiary", "SystemAccentColorTertiaryBrush", highlight);

            res["AccentFillColorDefaultBrush"] = CreateFrozenBrush(highlight);
            res["AccentFillColorSecondaryBrush"] = CreateFrozenBrush(highlight);
            res["AccentFillColorTertiaryBrush"] = CreateFrozenBrush(highlight);
            res["AccentFillColorSelectedTextBackgroundBrush"] = CreateFrozenBrush(highlight);

            res["AccentTextFillColorPrimaryBrush"] = CreateFrozenBrush(windowText);
            res["AccentTextFillColorSecondaryBrush"] = CreateFrozenBrush(windowText);
            res["AccentTextFillColorTertiaryBrush"] = CreateFrozenBrush(windowText);

            res["TextOnAccentFillColorPrimary"] = highlightText;
            res["TextOnAccentFillColorPrimaryBrush"] = CreateFrozenBrush(highlightText);
            res["TextOnAccentFillColorSecondary"] = highlightText;
            res["TextOnAccentFillColorSecondaryBrush"] = CreateFrozenBrush(highlightText);
            res["TextOnAccentFillColorSelectedText"] = highlightText;
            res["TextOnAccentFillColorSelectedTextBrush"] = CreateFrozenBrush(highlightText);

            res["AccentButtonBackground"] = CreateFrozenBrush(highlight);
            res["AccentButtonBackgroundPointerOver"] = CreateFrozenBrush(highlight);
            res["AccentButtonBackgroundPressed"] = CreateFrozenBrush(highlight);
            res["AccentButtonForeground"] = CreateFrozenBrush(highlightText);
            res["AccentButtonForegroundPointerOver"] = CreateFrozenBrush(highlightText);
            res["AccentButtonForegroundPressed"] = CreateFrozenBrush(highlightText);

            res["KernAccentSubtleFillBrush"] = CreateFrozenBrush(windowBg);
            res["KernSemanticCautionBrush"] = CreateFrozenBrush(windowText);
            res["KernSemanticCriticalBrush"] = CreateFrozenBrush(windowText);
            res["KernSemanticSuccessBrush"] = CreateFrozenBrush(windowText);

            bool darkBg = (windowBg.R * 0.299 + windowBg.G * 0.587 + windowBg.B * 0.114) < 128;
            string symbolKey = darkBg ? "KernSymbolDarkImage" : "KernSymbolLightImage";
            if (res.Contains(symbolKey)) res["KernActiveSymbolImage"] = res[symbolKey];
            string lockupKey = darkBg ? "KernHorizontalLogoDarkImage" : "KernHorizontalLogoLightImage";
            if (res.Contains(lockupKey)) res["KernActiveHorizontalLogoImage"] = res[lockupKey];
        }
        finally
        {
            _isApplying = prev;
        }
    }

    public static void ApplyKernAccentResources(ApplicationTheme theme)
    {
        bool prev = _isApplying;
        _isApplying = true;
        try
        {
            _lastAppliedTheme = theme;
            bool isLight = theme == ApplicationTheme.Light;

            Color primary = isLight ? LightAccentPrimary : DarkAccentPrimary;
            Color hover = isLight ? LightAccentHover : DarkAccentHover;
            Color pressed = isLight ? LightAccentPressed : DarkAccentPressed;
            Color textOnAccent = isLight ? LightTextOnAccent : DarkTextOnAccent;
            Color textOnAccentSecondary = isLight ? LightTextOnAccentSecondary : DarkTextOnAccentSecondary;
            Color accentText = isLight ? LightAccentText : DarkAccentText;

            // Inform WPF-UI's own accent manager with our exact WCAG-validated triad
            ApplicationAccentColorManager.Apply(
                systemAccent: primary,
                primaryAccent: primary,
                secondaryAccent: hover,
                tertiaryAccent: pressed);

            var res = Application.Current?.Resources;
            if (res == null) return;

            // Centralize every WPF-UI 4.0.2 semantic accent resource key cleanly (DynamicResource reactive)
            SetColorAndBrush(res, "SystemAccentColor", "SystemAccentColorBrush", primary);
            SetColorAndBrush(res, "SystemAccentColorPrimary", "SystemAccentColorPrimaryBrush", primary);
            SetColorAndBrush(res, "SystemAccentColorSecondary", "SystemAccentColorSecondaryBrush", hover);
            SetColorAndBrush(res, "SystemAccentColorTertiary", "SystemAccentColorTertiaryBrush", pressed);

            res["AccentFillColorDefaultBrush"] = CreateFrozenBrush(primary);
            res["AccentFillColorSecondaryBrush"] = CreateFrozenBrush(hover);
            res["AccentFillColorTertiaryBrush"] = CreateFrozenBrush(pressed);
            res["AccentFillColorSelectedTextBackgroundBrush"] = CreateFrozenBrush(primary);

            res["AccentTextFillColorPrimaryBrush"] = CreateFrozenBrush(accentText);
            res["AccentTextFillColorSecondaryBrush"] = CreateFrozenBrush(primary);
            res["AccentTextFillColorTertiaryBrush"] = CreateFrozenBrush(pressed);

            res["TextOnAccentFillColorPrimary"] = textOnAccent;
            res["TextOnAccentFillColorPrimaryBrush"] = CreateFrozenBrush(textOnAccent);
            res["TextOnAccentFillColorSecondary"] = textOnAccentSecondary;
            res["TextOnAccentFillColorSecondaryBrush"] = CreateFrozenBrush(textOnAccentSecondary);
            res["TextOnAccentFillColorSelectedText"] = textOnAccent;
            res["TextOnAccentFillColorSelectedTextBrush"] = CreateFrozenBrush(textOnAccent);

            // WPF-UI Primary Button explicit tokens (ensures crisp readable dark text on Dark Mint & white text on Light Mint!)
            res["AccentButtonBackground"] = CreateFrozenBrush(primary);
            res["AccentButtonBackgroundPointerOver"] = CreateFrozenBrush(hover);
            res["AccentButtonBackgroundPressed"] = CreateFrozenBrush(pressed);
            res["AccentButtonForeground"] = CreateFrozenBrush(textOnAccent);
            res["AccentButtonForegroundPointerOver"] = CreateFrozenBrush(textOnAccent);
            res["AccentButtonForegroundPressed"] = CreateFrozenBrush(textOnAccent);

            // Theme-reactive KERN geometric K mark & horizontal lockup for shell / About surfaces
            string symbolKey = isLight ? "KernSymbolLightImage" : "KernSymbolDarkImage";
            if (res.Contains(symbolKey))
                res["KernActiveSymbolImage"] = res[symbolKey];

            string lockupKey = isLight ? "KernHorizontalLogoLightImage" : "KernHorizontalLogoDarkImage";
            if (res.Contains(lockupKey))
                res["KernActiveHorizontalLogoImage"] = res[lockupKey];

            // Restrained subtle mint tint for selected chips/tabs (avoids neon-heavy solid blocks)
            Color subtleTint = isLight
                ? Color.FromArgb(0x14, 0x0A, 0x7E, 0x60)
                : Color.FromArgb(0x1C, 0x13, 0xD9, 0xA5);
            res["KernAccentSubtleFillBrush"] = CreateFrozenBrush(subtleTint);

            // Theme-reactive semantic status brushes (centralized from BrandTokens.xaml — WCAG AA contrast on Dark & Light)
            Color caution = ResolveColorResource(res, isLight ? "KernSemanticCautionLightColor" : "KernSemanticCautionDarkColor",
                isLight ? Color.FromRgb(0xB4, 0x53, 0x09) : Color.FromRgb(0xF5, 0x9E, 0x0B));
            Color critical = ResolveColorResource(res, isLight ? "KernSemanticCriticalLightColor" : "KernSemanticCriticalDarkColor",
                isLight ? Color.FromRgb(0xC4, 0x2B, 0x1C) : Color.FromRgb(0xEF, 0x44, 0x44));
            Color success = ResolveColorResource(res, isLight ? "KernSemanticSuccessLightColor" : "KernSemanticSuccessDarkColor",
                isLight ? Color.FromRgb(0x0F, 0x7B, 0x0F) : Color.FromRgb(0x6C, 0xCB, 0x5F));

            res["KernSemanticCautionBrush"] = CreateFrozenBrush(caution);
            res["KernSemanticCriticalBrush"] = CreateFrozenBrush(critical);
            res["KernSemanticSuccessBrush"] = CreateFrozenBrush(success);
        }
        finally
        {
            _isApplying = prev;
        }
    }

    private static Color ResolveColorResource(ResourceDictionary res, string key, Color fallback)
        => res.Contains(key) && res[key] is Color c ? c : fallback;

    private static void SetColorAndBrush(ResourceDictionary res, string colorKey, string brushKey, Color c)
    {
        res[colorKey] = c;
        res[brushKey] = CreateFrozenBrush(c);
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

namespace SentinelDriver.Core;

/// <summary>
/// Centralized provisional brand identity tokens (working name: KERN).
/// Updating DisplayName here and the locale "App.Title" keys rebrands the presentation layer
/// without breaking namespaces, persisted user data paths, or backup snapshots.
/// </summary>
public static class AppBrand
{
    public const string DisplayName = "KERN";
    public const string Version = "2.0";
    public const string DisplayTitleWithVersion = "KERN v2.0";
    public const string Tagline = "Windows System & Driver Utility";
    public const string AppUserModelId = "KERN.SentinelDriver";

    // Official KERN color reference hexes
    public const string AccentMintHex = "#13D9A5";
    public const string AccentMintLightHoverHex = "#2CE3B3";
    public const string AccentMintDarkPressedHex = "#0FB88B";

    // WCAG AA/AAA accessible deeper mint values for Light Theme fills & text
    public const string LightThemeAccentFillHex = "#0A7E60";
    public const string LightThemeAccentHoverHex = "#086D52";
    public const string LightThemeAccentPressedHex = "#065C45";

    public const string GraphiteHex = "#1C1D21";
    public const string FluentLightHex = "#F3F4F5";
    public const string NeutralBlackHex = "#111318";
    public const string NeutralCharcoalHex = "#24262B";
    public const string NeutralGrayHex = "#777B83";
    public const string NeutralLightGrayHex = "#D9DCE1";
    public const string NeutralWhiteHex = "#FFFFFF";
}

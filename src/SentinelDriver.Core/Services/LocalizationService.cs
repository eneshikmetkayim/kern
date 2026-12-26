using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace SentinelDriver.Core.Services;

public sealed record LanguageOption(string Code, string NativeName, bool IsRtl = false);

/// <summary>
/// Ultra-low-memory lazy-loading i18n service supporting 22 bundled languages + System Auto + RTL.
/// Keeps ONLY the currently active language dictionary (+ en-US fallback) in memory; unloads previous
/// dictionaries immediately on switch.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    public static IReadOnlyList<LanguageOption> SupportedLanguages { get; } = new LanguageOption[]
    {
        new("en-US", "English (US)"),
        new("tr-TR", "Türkçe"),
        new("de-DE", "Deutsch"),
        new("fr-FR", "Français"),
        new("es-ES", "Español"),
        new("pt-BR", "Português (Brasil)"),
        new("it-IT", "Italiano"),
        new("ru-RU", "Русский"),
        new("ja-JP", "日本語"),
        new("ko-KR", "한국어"),
        new("zh-CN", "简体中文"),
        new("zh-TW", "繁體中文"),
        new("ar-SA", "العربية", IsRtl: true),
        new("nl-NL", "Nederlands"),
        new("pl-PL", "Polski"),
        new("uk-UA", "Українська"),
        new("sv-SE", "Svenska"),
        new("cs-CZ", "Čeština"),
        new("hi-IN", "हिन्दी"),
        new("id-ID", "Bahasa Indonesia"),
        new("vi-VN", "Tiếng Việt"),
        new("az-AZ", "Azərbaycan dili")
    };

    private static readonly HashSet<string> RtlPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "he", "fa", "ur"
    };

    private readonly Assembly _resourceAssembly;
    private readonly Dictionary<string, string> _fallbackEn;
    private Dictionary<string, string> _activeDict;
    private string _activeCultureCode = "en-US";
    private bool _isRtl;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string, bool>? LanguageChanged;

    public LocalizationService(Assembly? resourceAssembly = null)
    {
        _resourceAssembly = resourceAssembly ?? typeof(LocalizationService).Assembly;
        _fallbackEn = LoadDictionaryFromResource("en-US");
        _activeDict = _fallbackEn;
        _activeCultureCode = "en-US";
        _isRtl = false;
    }

    public string ActiveCultureCode => _activeCultureCode;
    public bool IsRtl => _isRtl;

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;

        if (_activeDict.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
            return val;

        if (_fallbackEn.TryGetValue(key, out var fb) && !string.IsNullOrEmpty(fb))
            return fb;

        return key;
    }

    public string Format(string key, params object?[] args)
    {
        string template = Get(key);
        try
        {
            return string.Format(CultureInfo.CurrentUICulture, template, args);
        }
        catch
        {
            return template;
        }
    }

    public static string ResolveCultureCode(string? requested, CultureInfo? systemCulture = null)
    {
        string target = string.IsNullOrWhiteSpace(requested) || requested.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? (systemCulture ?? CultureInfo.InstalledUICulture).Name
            : requested.Trim();

        // 1. Exact BCP-47 match
        var exact = SupportedLanguages.FirstOrDefault(l => l.Code.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.Code;

        // 2. Neutral 2-letter language fallback (e.g. "tr" -> "tr-TR", "pt-PT" -> "pt-BR", "zh-Hans" -> "zh-CN")
        string twoLetter = target.Split('-', '_')[0];
        if (target.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
            target.EndsWith("-TW", StringComparison.OrdinalIgnoreCase) ||
            target.EndsWith("-HK", StringComparison.OrdinalIgnoreCase))
            return "zh-TW";

        var neutral = SupportedLanguages.FirstOrDefault(l =>
            l.Code.StartsWith(twoLetter + "-", StringComparison.OrdinalIgnoreCase) ||
            l.Code.Equals(twoLetter, StringComparison.OrdinalIgnoreCase));
        if (neutral != null) return neutral.Code;

        // 3. Fallback to en-US
        return "en-US";
    }

    public static bool IsCultureRtl(string cultureCode)
    {
        if (string.IsNullOrWhiteSpace(cultureCode)) return false;
        var opt = SupportedLanguages.FirstOrDefault(l => l.Code.Equals(cultureCode, StringComparison.OrdinalIgnoreCase));
        if (opt != null) return opt.IsRtl;
        string prefix = cultureCode.Split('-', '_')[0];
        return RtlPrefixes.Contains(prefix);
    }

    public string SetLanguage(string? requestedCode, CultureInfo? systemCulture = null)
    {
        string resolved = ResolveCultureCode(requestedCode, systemCulture);
        bool rtl = IsCultureRtl(resolved);

        // Unload previous active dictionary by replacing reference (only active + en-US stay in memory!)
        _activeDict = resolved.Equals("en-US", StringComparison.OrdinalIgnoreCase)
            ? _fallbackEn
            : LoadDictionaryFromResource(resolved);
        _activeCultureCode = resolved;
        _isRtl = rtl;

        try
        {
            var ci = CultureInfo.GetCultureInfo(resolved);
            CultureInfo.DefaultThreadCurrentUICulture = ci;
            CultureInfo.DefaultThreadCurrentCulture = ci;
        }
        catch { }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveCultureCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRtl)));
        LanguageChanged?.Invoke(resolved, rtl);
        return resolved;
    }

    public IReadOnlyDictionary<string, string> LoadLanguageDictionaryReadOnly(string cultureCode)
        => LoadDictionaryFromResource(cultureCode);

    private Dictionary<string, string> LoadDictionaryFromResource(string cultureCode)
    {
        string suffix = $".Resources.i18n.{cultureCode}.json";
        string? resName = _resourceAssembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

        if (resName == null)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        using var stream = _resourceAssembly.GetManifestResourceStream(resName);
        if (stream == null)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        return parsed != null
            ? new Dictionary<string, string>(parsed, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
    }
}

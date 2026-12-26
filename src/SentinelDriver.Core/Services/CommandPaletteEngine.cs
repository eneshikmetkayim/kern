namespace SentinelDriver.Core.Services;

public sealed record CommandPaletteItem(
    string Id,
    string Title,
    string Subtitle,
    string Category,
    string ActionType,
    string ActionPayload,
    string ShortcutHint = "");

public static class CommandPaletteEngine
{
    public static IReadOnlyList<CommandPaletteItem> BuildDefaultItems() => new[]
    {
        // Pages (Exact Windows 11 Sidebar Labels)
        new CommandPaletteItem("nav.dashboard", "Ana Sayfa", "Cihaz özeti, sürücü durumu ve hızlı eylemler", "Sayfalar", "Navigate", "Dashboard"),
        new CommandPaletteItem("nav.updates", "Sürücü Güncelleme", "Microsoft Update Catalog derin .inf ve WHCP doğrulaması", "Sayfalar", "Navigate", "Updates"),
        new CommandPaletteItem("nav.missing", "Eksik Sürücüler", "Hatalı, sürücüsüz ve CPU uyumsuz aygıtlar", "Sayfalar", "Navigate", "Missing"),
        new CommandPaletteItem("nav.oem", "Anakart ve OEM", "HP, ASUS, MSI, Lenovo, Gigabyte, ASRock, Dell ve GPU portalları", "Sayfalar", "Navigate", "Oem"),
        new CommandPaletteItem("nav.tuning", "MSI ve Gecikme", "PCIe MSI Mode, MMCSS, zamanlayıcı çözünürlüğü ve nt_rtf64", "Sayfalar", "Navigate", "Tuning"),
        new CommandPaletteItem("nav.schedule", "Zamanlama ve Yedek", "Görev Zamanlayıcı, görünüm malzemesi ve atomik geri alma", "Sayfalar", "Navigate", "Schedule"),
        new CommandPaletteItem("nav.wizard", "Hızlı Sihirbaz", "4 adımlı güvenli kurulum ve bakım rehberi", "Sihirbaz", "Navigate", "Wizard"),
        new CommandPaletteItem("nav.feedback", "Geri Bildirim", "Anonim tanılama paketi (.zip) veya hata raporu oluştur", "Destek", "Navigate", "Feedback"),

        // Quick Actions
        new CommandPaletteItem("act.scan_all", "Güncelleştirmeleri denetle", "Donanım envanteri ve Microsoft Update Catalog taramasını başlat", "Komutlar", "Command", "RunFullScan"),
        new CommandPaletteItem("act.scan_missing", "Eksik sürücüleri tara", "Donanım envanterini yenile ve Eksik Sürücüler sayfasını aç", "Komutlar", "Command", "ScanMissing"),
        new CommandPaletteItem("act.refresh_hw", "Donanım bilgilerini yenile", "SMBIOS, PnP, OEM, MSI Mode ve gecikme durumunu güncelle", "Komutlar", "Command", "RefreshHardware"),
        new CommandPaletteItem("act.toggle_sidebar", "Gezinti bölmesini daralt veya genişlet", "Sol menüyü simge şeridi veya tam görünüm arasında değiştir", "Görünüm", "Command", "ToggleSidebar", "Ctrl+B"),
        new CommandPaletteItem("act.toggle_backdrop", "Pencere malzemesini değiştir (Mica / Acrylic)", "Windows 11 Mica ve Acrylic arka planı arasında geçiş yap", "Görünüm", "Command", "ToggleBackdrop"),
        new CommandPaletteItem("act.uac", "Yönetici olarak yeniden başlat (UAC)", "Sürücü kurulumu ve MSI Mode yazma işlemleri için yetki yükselt", "Sistem", "Command", "RelaunchAdmin")
    };

    public static IReadOnlyList<CommandPaletteItem> Filter(
        IEnumerable<CommandPaletteItem> source,
        string? query,
        int maxResults = 16)
    {
        if (string.IsNullOrWhiteSpace(query))
            return source.Take(maxResults).ToList();

        string q = query.Trim();
        var scored = new List<(CommandPaletteItem Item, int Score)>();

        foreach (var item in source)
        {
            int score = ComputeFuzzyScore(item, q);
            if (score > 0)
                scored.Add((item, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.Title, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(x => x.Item)
            .ToList();
    }

    public static int ComputeFuzzyScore(CommandPaletteItem item, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return 1;

        string title = NormalizeTurkish(item.Title);
        string sub = NormalizeTurkish(item.Subtitle);
        string cat = NormalizeTurkish(item.Category);
        string q = NormalizeTurkish(query);

        if (title.Equals(q, StringComparison.OrdinalIgnoreCase)) return 1000;
        if (title.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 850;
        if (title.Contains(q, StringComparison.OrdinalIgnoreCase)) return 700;
        if (cat.Contains(q, StringComparison.OrdinalIgnoreCase)) return 520;
        if (sub.Contains(q, StringComparison.OrdinalIgnoreCase)) return 450;

        // Multi-word token match (e.g. "msi lag" or "hata rapor")
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 1)
        {
            string combined = $"{title} {cat} {sub}";
            if (tokens.All(t => combined.Contains(t, StringComparison.OrdinalIgnoreCase)))
                return 600;
        }

        // Subsequence fuzzy match (e.g. "hzbs" -> "Hizli Bakim Sihirbazi")
        int subseq = SubsequenceScore(title, q);
        if (subseq > 0) return 200 + subseq;

        return 0;
    }

    private static int SubsequenceScore(string text, string pattern)
    {
        int ti = 0;
        int pi = 0;
        int consecutive = 0;
        int bonus = 0;

        while (ti < text.Length && pi < pattern.Length)
        {
            if (char.ToLowerInvariant(text[ti]) == char.ToLowerInvariant(pattern[pi]))
            {
                pi++;
                consecutive++;
                bonus += consecutive * 5;
            }
            else
            {
                consecutive = 0;
            }
            ti++;
        }

        return pi == pattern.Length ? bonus : 0;
    }

    private static string NormalizeTurkish(string s) => s
        .Replace('İ', 'I').Replace('ı', 'i')
        .Replace('Ğ', 'G').Replace('ğ', 'g')
        .Replace('Ü', 'U').Replace('ü', 'u')
        .Replace('Ş', 'S').Replace('ş', 's')
        .Replace('Ö', 'O').Replace('ö', 'o')
        .Replace('Ç', 'C').Replace('ç', 'c');
}

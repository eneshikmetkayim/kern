using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed record FeedbackSubmissionDraft
{
    public string Category { get; init; } = "Bug Report";
    public string UserNote { get; init; } = string.Empty;
    public string AppVersion { get; init; } = "2.0.0";
    public SystemHardwareInfo SystemInfo { get; init; } = new();
    public string? LastErrorSummary { get; init; }
    public string RecentLogs { get; init; } = string.Empty;
    public int TotalDriversCount { get; init; }
    public int UpdatesAvailableCount { get; init; }
    public int MissingDevicesCount { get; init; }
}

public sealed class FeedbackBundleService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _diagnosticsDir;

    public const string DefaultGitHubIssuesUrl = "https://github.com/eneshikmetkayim/kern/issues/new";
    public const string DefaultFeedbackEmail = "support@sentineldriver.local";

    public FeedbackBundleService(string? diagnosticsDir = null)
    {
        _diagnosticsDir = diagnosticsDir ?? Path.Combine(SentinelPaths.BaseDataDir, "Diagnostics");
    }

    public string BuildSanitizedMarkdownReport(FeedbackSubmissionDraft draft)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {AppBrand.DisplayName} Feedback — {DiagnosticLogger.SanitizeText(draft.Category)}");
        sb.AppendLine();
        sb.AppendLine($"- **App Version:** {AppBrand.DisplayName} v{draft.AppVersion}");
        sb.AppendLine($"- **Operating System:** {DiagnosticLogger.SanitizeText(draft.SystemInfo.OsName)} {draft.SystemInfo.OsDisplayVersion} (Build {draft.SystemInfo.OsBuild}, {draft.SystemInfo.Architecture})");
        sb.AppendLine($"- **System / Motherboard:** {DiagnosticLogger.SanitizeText(draft.SystemInfo.SystemManufacturer)} {DiagnosticLogger.SanitizeText(draft.SystemInfo.SystemModel)} | Board: {DiagnosticLogger.SanitizeText(draft.SystemInfo.BaseBoardProduct)} | BIOS: {DiagnosticLogger.SanitizeText(draft.SystemInfo.BiosVersion)}");
        sb.AppendLine($"- **CPU / GPU:** {DiagnosticLogger.SanitizeText(draft.SystemInfo.CpuName)} | {DiagnosticLogger.SanitizeText(string.Join(" + ", draft.SystemInfo.Gpus))}");
        sb.AppendLine($"- **Scan Summary:** {draft.TotalDriversCount} drivers, {draft.UpdatesAvailableCount} updates, {draft.MissingDevicesCount} missing/problem");
        sb.AppendLine($"- **Privacy:** Personal file paths, passwords, tokens, and usernames have been automatically redacted.");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(draft.UserNote))
        {
            sb.AppendLine("### User Description");
            sb.AppendLine(DiagnosticLogger.SanitizeText(draft.UserNote.Trim()));
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(draft.LastErrorSummary))
        {
            sb.AppendLine("### Last Error Summary");
            sb.AppendLine("```text");
            sb.AppendLine(DiagnosticLogger.SanitizeText(draft.LastErrorSummary.Trim()));
            sb.AppendLine("```");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(draft.RecentLogs))
        {
            sb.AppendLine("### Recent Diagnostic Logs");
            sb.AppendLine("```text");
            var lines = DiagnosticLogger.SanitizeText(draft.RecentLogs)
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .TakeLast(25);
            foreach (var line in lines)
                sb.AppendLine(line);
            sb.AppendLine("```");
        }

        return sb.ToString();
    }

    public string CreateDiagnosticZipBundle(FeedbackSubmissionDraft draft)
    {
        Directory.CreateDirectory(_diagnosticsDir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string zipPath = Path.Combine(_diagnosticsDir, $"SentinelDriver-Feedback-{stamp}.zip");

        var sanitizedHardware = new
        {
            draft.AppVersion,
            draft.Category,
            Timestamp = DateTimeOffset.Now,
            OsName = DiagnosticLogger.SanitizeText(draft.SystemInfo.OsName),
            draft.SystemInfo.OsDisplayVersion,
            draft.SystemInfo.OsBuild,
            draft.SystemInfo.Architecture,
            SystemManufacturer = DiagnosticLogger.SanitizeText(draft.SystemInfo.SystemManufacturer),
            SystemModel = DiagnosticLogger.SanitizeText(draft.SystemInfo.SystemModel),
            BaseBoardProduct = DiagnosticLogger.SanitizeText(draft.SystemInfo.BaseBoardProduct),
            BiosVersion = DiagnosticLogger.SanitizeText(draft.SystemInfo.BiosVersion),
            CpuName = DiagnosticLogger.SanitizeText(draft.SystemInfo.CpuName),
            draft.SystemInfo.CpuVendor,
            Gpus = draft.SystemInfo.Gpus.Select(DiagnosticLogger.SanitizeText).ToArray(),
            draft.SystemInfo.TotalRamGb,
            draft.SystemInfo.IsElevated,
            draft.TotalDriversCount,
            draft.UpdatesAvailableCount,
            draft.MissingDevicesCount
        };

        var reportJson = new
        {
            draft.Category,
            UserNote = DiagnosticLogger.SanitizeText(draft.UserNote),
            LastError = DiagnosticLogger.SanitizeText(draft.LastErrorSummary),
            MarkdownSummary = BuildSanitizedMarkdownReport(draft),
            CreatedAt = DateTimeOffset.Now
        };

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        WriteZipEntry(archive, "report.json", JsonSerializer.Serialize(reportJson, JsonOpts));
        WriteZipEntry(archive, "hardware_summary.json", JsonSerializer.Serialize(sanitizedHardware, JsonOpts));
        WriteZipEntry(archive, "app.log", DiagnosticLogger.SanitizeText(draft.RecentLogs));

        return zipPath;
    }

    public string BuildGitHubIssueUrl(FeedbackSubmissionDraft draft, string? issuesBaseUrl = null)
    {
        string baseUrl = string.IsNullOrWhiteSpace(issuesBaseUrl) ? DefaultGitHubIssuesUrl : issuesBaseUrl.Trim();
        string title = $"[{draft.Category}] {AppBrand.DisplayName} v{draft.AppVersion} - {draft.SystemInfo.SystemModel}".Trim();
        string body = BuildSanitizedMarkdownReport(draft);
        if (body.Length > 1800)
            body = body[..1800] + "\n\n...(attach the .zip diagnostic bundle for the full report)";

        return $"{baseUrl}?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
    }

    public string BuildMailtoUrl(FeedbackSubmissionDraft draft, string? emailAddress = null)
    {
        string to = string.IsNullOrWhiteSpace(emailAddress) ? DefaultFeedbackEmail : emailAddress.Trim();
        string subject = $"[{AppBrand.DisplayName} {draft.Category}] {draft.SystemInfo.SystemModel}";
        string body = BuildSanitizedMarkdownReport(draft);
        if (body.Length > 1400)
            body = body[..1400] + "\n...(attach the .zip bundle for more details)";

        return $"mailto:{to}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body)}";
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content ?? string.Empty);
    }
}

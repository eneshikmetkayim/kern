using System.Text;
using System.Text.RegularExpressions;

namespace SentinelDriver.Core.Services;

public sealed record DiagnosticLogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Source,
    string Message,
    string? ExceptionSummary = null);

public sealed class DiagnosticLogger
{
    private const int MaxRingEntries = 250;
    private const long MaxLogFileBytes = 512 * 1024; // 512 KB rotation

    private static readonly Regex UserPathRegex = new(
        @"([A-Za-z]:\\Users\\)([^\\/:*?""<>|\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SecretTokenRegex = new(
        @"(password|passwd|pwd|token|apikey|api_key|secret|bearer)\s*[:=]\s*([^\s,;""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly Queue<DiagnosticLogEntry> _ring = new();
    private readonly string _logsDirectory;

    public event Action<DiagnosticLogEntry>? ErrorLogged;

    public DiagnosticLogger(string? logsDirectory = null)
    {
        _logsDirectory = logsDirectory ?? Path.Combine(SentinelPaths.BaseDataDir, "Logs");
    }

    public string CurrentLogFilePath => Path.Combine(_logsDirectory, "sentinel.log");

    public void Info(string source, string message) => Write("INFO", source, message, null);
    public void Warn(string source, string message) => Write("WARN", source, message, null);

    public void Error(string source, string message, Exception? ex = null)
    {
        string? exSummary = ex == null ? null : SanitizeText($"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        Write("ERROR", source, message, exSummary);
    }

    public IReadOnlyList<DiagnosticLogEntry> GetRecentEntries(int maxCount = 80)
    {
        lock (_gate)
        {
            return _ring.Reverse().Take(maxCount).Reverse().ToList();
        }
    }

    public DiagnosticLogEntry? GetLastError()
    {
        lock (_gate)
        {
            return _ring.Reverse().FirstOrDefault(e => e.Level == "ERROR");
        }
    }

    public string ExportRecentLogsAsText(int maxCount = 80)
    {
        var entries = GetRecentEntries(maxCount);
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            sb.AppendLine($"[{e.Timestamp:yyyy-MM-dd HH:mm:ss}] [{e.Level}] [{e.Source}] {e.Message}");
            if (!string.IsNullOrWhiteSpace(e.ExceptionSummary))
                sb.AppendLine(e.ExceptionSummary);
        }
        return sb.ToString();
    }

    public static string SanitizeText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string s = UserPathRegex.Replace(input, "$1<USER>");
        s = SecretTokenRegex.Replace(s, "$1=<REDACTED>");
        return s;
    }

    private void Write(string level, string source, string message, string? exSummary)
    {
        var entry = new DiagnosticLogEntry(
            DateTimeOffset.Now,
            level,
            source,
            SanitizeText(message),
            exSummary);

        lock (_gate)
        {
            _ring.Enqueue(entry);
            while (_ring.Count > MaxRingEntries)
                _ring.Dequeue();

            try
            {
                Directory.CreateDirectory(_logsDirectory);
                RotateIfNeeded();
                var line = new StringBuilder();
                line.Append($"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss}] [{entry.Level}] [{entry.Source}] {entry.Message}");
                if (!string.IsNullOrWhiteSpace(entry.ExceptionSummary))
                    line.AppendLine().Append(entry.ExceptionSummary);
                line.AppendLine();
                File.AppendAllText(CurrentLogFilePath, line.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        if (level == "ERROR")
            ErrorLogged?.Invoke(entry);
    }

    private void RotateIfNeeded()
    {
        try
        {
            if (!File.Exists(CurrentLogFilePath)) return;
            var fi = new FileInfo(CurrentLogFilePath);
            if (fi.Length < MaxLogFileBytes) return;

            string prevPath = Path.Combine(_logsDirectory, "sentinel.prev.log");
            if (File.Exists(prevPath)) File.Delete(prevPath);
            File.Move(CurrentLogFilePath, prevPath);
        }
        catch { }
    }
}

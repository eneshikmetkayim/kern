using System.Text;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Thread-safe bounded ring-buffer console logger (max 2,000 lines) for live streaming download,
/// verification, backup, and installation activity with zero unbounded memory growth.
/// </summary>
public sealed class LiveConsoleLogger
{
    public const int DefaultMaxLines = 2000;

    private readonly object _lock = new();
    private readonly LinkedList<ConsoleLogEntry> _entries = new();
    private readonly int _maxLines;
    private long _sequence;

    public LiveConsoleLogger(int maxLines = DefaultMaxLines)
    {
        _maxLines = Math.Clamp(maxLines, 100, 10000);
    }

    public int MaxLines => _maxLines;

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    public event Action<ConsoleLogEntry>? EntryAdded;
    public event Action? Cleared;

    public ConsoleLogEntry Log(ConsoleLogLevel level, string jobTag, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            message = "-";

        ConsoleLogEntry entry;
        lock (_lock)
        {
            entry = new ConsoleLogEntry
            {
                SequenceId = ++_sequence,
                Timestamp = DateTimeOffset.Now,
                Level = level,
                JobTag = string.IsNullOrWhiteSpace(jobTag) ? "SYSTEM" : jobTag.Trim(),
                Message = message.TrimEnd()
            };

            _entries.AddLast(entry);
            while (_entries.Count > _maxLines)
                _entries.RemoveFirst();
        }

        EntryAdded?.Invoke(entry);
        return entry;
    }

    public IReadOnlyList<ConsoleLogEntry> GetSnapshot(string? categoryFilter = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(categoryFilter) || categoryFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
                return _entries.ToList();

            return _entries.Where(e => MatchesFilter(e, categoryFilter)).ToList();
        }
    }

    public static bool MatchesFilter(ConsoleLogEntry entry, string? categoryFilter)
    {
        if (string.IsNullOrWhiteSpace(categoryFilter) || categoryFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
            return true;

        return categoryFilter.ToLowerInvariant() switch
        {
            "download" => entry.Level is ConsoleLogLevel.Download or ConsoleLogLevel.Verify,
            "install" => entry.Level is ConsoleLogLevel.Install or ConsoleLogLevel.Success,
            "backup" => entry.Level is ConsoleLogLevel.Backup,
            "error" => entry.Level is ConsoleLogLevel.Warning or ConsoleLogLevel.Error,
            _ => true
        };
    }

    public string ExportText(string? categoryFilter = null)
    {
        var items = GetSnapshot(categoryFilter);
        var sb = new StringBuilder(items.Count * 96);
        foreach (var item in items)
            sb.AppendLine($"[{item.TimeText}] [{item.LevelTag,-7}] [{item.JobTag}] {item.Message}");
        return sb.ToString();
    }

    public void Clear()
    {
        lock (_lock) _entries.Clear();
        Cleared?.Invoke();
    }
}

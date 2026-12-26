using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public interface IRegistryAccessor
{
    (bool Existed, RegistryValueKind Kind, object? Value) ReadValue(string hive, string subKeyPath, string valueName);
    void WriteValue(string hive, string subKeyPath, string valueName, object value, RegistryValueKind kind);
    void DeleteValue(string hive, string subKeyPath, string valueName);
}

public sealed class WindowsRegistryAccessor : IRegistryAccessor
{
    private static RegistryKey ResolveRoot(string hive) => hive.ToUpperInvariant() switch
    {
        "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
        "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
        _ => Registry.LocalMachine
    };

    public (bool Existed, RegistryValueKind Kind, object? Value) ReadValue(string hive, string subKeyPath, string valueName)
    {
        using var key = ResolveRoot(hive).OpenSubKey(subKeyPath, writable: false);
        if (key == null)
            return (false, RegistryValueKind.Unknown, null);

        var val = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (val == null)
            return (false, RegistryValueKind.Unknown, null);

        var kind = key.GetValueKind(valueName);
        return (true, kind, val);
    }

    public void WriteValue(string hive, string subKeyPath, string valueName, object value, RegistryValueKind kind)
    {
        using var key = ResolveRoot(hive).CreateSubKey(subKeyPath, writable: true)
                        ?? throw new UnauthorizedAccessException($"Kayıt defteri anahtarı açılamadı: {hive}\\{subKeyPath}");
        key.SetValue(valueName, value, kind);
    }

    public void DeleteValue(string hive, string subKeyPath, string valueName)
    {
        using var key = ResolveRoot(hive).OpenSubKey(subKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

public sealed class RegistryBackupService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly IRegistryAccessor _registry;
    private readonly string _backupsDirectory;

    public RegistryBackupService(IRegistryAccessor? registry = null, string? backupsDirectory = null)
    {
        _registry = registry ?? new WindowsRegistryAccessor();
        _backupsDirectory = backupsDirectory ?? SentinelPaths.RegistryBackupsDir;
    }

    public sealed record PendingRegistryWrite(
        string Hive,
        string SubKeyPath,
        string ValueName,
        object? NewValue,
        RegistryValueKind ValueKind,
        bool DeleteInstead = false);

    /// <summary>
    /// Atomically captures the exact pre-change state (including existed == false!) to JSON,
    /// then applies every write. On rollback, any value with existed == false is explicitly deleted via DeleteValue.
    /// </summary>
    public BackupSnapshot ApplyWithAtomicBackup(string description, IReadOnlyList<PendingRegistryWrite> writes)
    {
        Directory.CreateDirectory(_backupsDirectory);

        var records = new List<RegistryChangeRecord>();
        foreach (var w in writes)
        {
            var (existed, existingKind, existingVal) = _registry.ReadValue(w.Hive, w.SubKeyPath, w.ValueName);
            records.Add(new RegistryChangeRecord
            {
                Hive = w.Hive,
                SubKeyPath = w.SubKeyPath,
                ValueName = w.ValueName,
                Existed = existed,
                ValueKind = (existed ? existingKind : w.ValueKind).ToString(),
                PreviousValue = SerializeRegValue(existingVal, existingKind),
                NewValue = w.DeleteInstead ? null : SerializeRegValue(w.NewValue, w.ValueKind)
            });
        }

        string id = Guid.NewGuid().ToString("N")[..12];
        string fileName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{id}.json";
        string snapshotPath = Path.Combine(_backupsDirectory, fileName);

        var snapshot = new BackupSnapshot
        {
            Id = id,
            Timestamp = DateTimeOffset.Now,
            Type = BackupSnapshotType.Registry,
            Description = description,
            SnapshotPath = snapshotPath,
            BackupDirectory = _backupsDirectory,
            RegistryChanges = records
        };

        // Write backup snapshot BEFORE modifying registry
        File.WriteAllText(snapshotPath, JsonSerializer.Serialize(snapshot, JsonOpts));

        // Apply registry writes
        foreach (var w in writes)
        {
            if (w.DeleteInstead)
                _registry.DeleteValue(w.Hive, w.SubKeyPath, w.ValueName);
            else if (w.NewValue != null)
                _registry.WriteValue(w.Hive, w.SubKeyPath, w.ValueName, w.NewValue, w.ValueKind);
        }

        return snapshot;
    }

    public BackupSnapshot RollbackSnapshot(BackupSnapshot snapshot)
    {
        // Reverse order so multiple edits to the same key unwind cleanly
        for (int i = snapshot.RegistryChanges.Count - 1; i >= 0; i--)
        {
            var change = snapshot.RegistryChanges[i];
            if (!change.Existed)
            {
                // Critical fix over reg import: explicitly DELETE values that did not exist before!
                _registry.DeleteValue(change.Hive, change.SubKeyPath, change.ValueName);
            }
            else
            {
                var kind = Enum.TryParse<RegistryValueKind>(change.ValueKind, ignoreCase: true, out var parsed)
                    ? parsed
                    : RegistryValueKind.String;
                var val = DeserializeRegValue(change.PreviousValue, kind);
                if (val != null)
                    _registry.WriteValue(change.Hive, change.SubKeyPath, change.ValueName, val, kind);
            }
        }

        var updated = snapshot with { IsRolledBack = true, RolledBackAt = DateTimeOffset.Now };
        if (!string.IsNullOrWhiteSpace(snapshot.SnapshotPath) && File.Exists(snapshot.SnapshotPath))
            File.WriteAllText(snapshot.SnapshotPath, JsonSerializer.Serialize(updated, JsonOpts));

        return updated;
    }

    public IReadOnlyList<BackupSnapshot> ListRegistrySnapshots()
    {
        var list = new List<BackupSnapshot>();
        if (!Directory.Exists(_backupsDirectory)) return list;

        foreach (var file in Directory.GetFiles(_backupsDirectory, "*.json"))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<BackupSnapshot>(File.ReadAllText(file));
                if (snap != null)
                    list.Add(snap with { SnapshotPath = file });
            }
            catch { }
        }

        return list.OrderByDescending(s => s.Timestamp).ToList();
    }

    private static string? SerializeRegValue(object? val, RegistryValueKind kind)
    {
        if (val == null) return null;
        return kind switch
        {
            RegistryValueKind.Binary when val is byte[] bytes => Convert.ToBase64String(bytes),
            RegistryValueKind.MultiString when val is string[] arr => JsonSerializer.Serialize(arr),
            _ => Convert.ToString(val, CultureInfo.InvariantCulture)
        };
    }

    private static object? DeserializeRegValue(string? serialized, RegistryValueKind kind)
    {
        if (serialized == null) return null;
        return kind switch
        {
            RegistryValueKind.DWord => int.TryParse(serialized, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dw)
                ? dw
                : unchecked((int)uint.Parse(serialized, CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => long.Parse(serialized, CultureInfo.InvariantCulture),
            RegistryValueKind.Binary => Convert.FromBase64String(serialized),
            RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(serialized) ?? Array.Empty<string>(),
            _ => serialized
        };
    }
}

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public sealed class SchedulerService
{
    public const string TaskName = "SentinelDriver-PeriodicCheck";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public ScheduleConfig LoadConfig()
    {
        ScheduleConfig config = new();
        try
        {
            if (File.Exists(SentinelPaths.ScheduleConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<ScheduleConfig>(File.ReadAllText(SentinelPaths.ScheduleConfigPath));
                if (loaded != null) config = loaded;
            }
        }
        catch { }

        // Read-only query to inspect whether task exists in Windows Task Scheduler
        var (exists, nextRun, lastRun) = QueryTaskStatus();
        return config with
        {
            IsTaskRegistered = exists,
            NextRunTime = nextRun,
            LastRunTime = lastRun
        };
    }

    public async Task<(bool Success, string Message, ScheduleConfig UpdatedConfig)> SaveAndApplyScheduleAsync(
        ScheduleConfig config,
        string? executablePath = null,
        CancellationToken ct = default)
    {
        SentinelPaths.EnsureDirectories();
        string exe = executablePath ?? Environment.ProcessPath ?? "SentinelDriver.App.exe";

        if (config.Interval == ScheduleInterval.Disabled)
        {
            await RunSchTasksAsync($"/Delete /TN \"{TaskName}\" /F", ct).ConfigureAwait(false);
            var saved = config with { IsTaskRegistered = false, NextRunTime = string.Empty };
            await File.WriteAllTextAsync(SentinelPaths.ScheduleConfigPath, JsonSerializer.Serialize(saved, JsonOpts), ct).ConfigureAwait(false);
            return (true, "Zamanlanmış sürücü kontrolü devre dışı bırakıldı.", saved);
        }

        string time = Regex.IsMatch(config.TimeOfDay ?? "", @"^\d{2}:\d{2}$") ? config.TimeOfDay! : "10:00";
        string scheduleArgs = config.Interval switch
        {
            ScheduleInterval.OnLogon => "/SC ONLOGON",
            ScheduleInterval.Daily => $"/SC DAILY /ST {time}",
            ScheduleInterval.Every3Days => $"/SC DAILY /MO 3 /ST {time}",
            ScheduleInterval.Weekly => $"/SC WEEKLY /D MON /ST {time}",
            _ => $"/SC DAILY /ST {time}"
        };

        string tr = $"\\\"{exe}\\\" --background-check";
        string args = $"/Create /F /TN \"{TaskName}\" {scheduleArgs} /TR \"{tr}\"";

        var (ok, output) = await RunSchTasksAsync(args, ct).ConfigureAwait(false);
        var (exists, nextRun, lastRun) = QueryTaskStatus();
        var updated = config with
        {
            IsTaskRegistered = exists,
            NextRunTime = nextRun,
            LastRunTime = lastRun
        };

        await File.WriteAllTextAsync(SentinelPaths.ScheduleConfigPath, JsonSerializer.Serialize(updated, JsonOpts), ct).ConfigureAwait(false);

        return ok
            ? (true, $"Zamanlayıcı kaydedildi ({config.Interval}).", updated)
            : (false, $"Task Scheduler kaydı başarısız: {output}", updated);
    }

    public void SaveLastCheckSummary(LastCheckSummary summary)
    {
        SentinelPaths.EnsureDirectories();
        File.WriteAllText(SentinelPaths.LastCheckPath, JsonSerializer.Serialize(summary, JsonOpts));
    }

    public LastCheckSummary? LoadLastCheckSummary()
    {
        try
        {
            if (File.Exists(SentinelPaths.LastCheckPath))
                return JsonSerializer.Deserialize<LastCheckSummary>(File.ReadAllText(SentinelPaths.LastCheckPath));
        }
        catch { }
        return null;
    }

    public static (bool Exists, string NextRunTime, string LastRunTime) QueryTaskStatus()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\" /FO LIST /V",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, "", "");
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);
            if (p.ExitCode != 0)
                return (false, "", "");

            string nextRun = ExtractField(output, "Next Run Time", "Sonraki Çalıştırma Zamanı");
            string lastRun = ExtractField(output, "Last Run Time", "Son Çalıştırma Zamanı");
            return (true, nextRun, lastRun);
        }
        catch
        {
            return (false, "", "");
        }
    }

    private static string ExtractField(string text, params string[] labels)
    {
        foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var label in labels)
            {
                if (line.StartsWith(label, StringComparison.OrdinalIgnoreCase))
                {
                    int colon = line.IndexOf(':');
                    if (colon >= 0 && colon + 1 < line.Length)
                        return line[(colon + 1)..].Trim();
                }
            }
        }
        return string.Empty;
    }

    private static async Task<(bool Ok, string Output)> RunSchTasksAsync(string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi);
        if (p == null) return (false, "schtasks.exe başlatılamadı.");
        var stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var stderr = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode == 0, $"{stdout}\n{stderr}".Trim());
    }
}

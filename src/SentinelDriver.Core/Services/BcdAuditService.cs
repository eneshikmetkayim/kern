using System.Diagnostics;
using System.Text.RegularExpressions;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Science-based, anti-placebo Windows 11 BCD Timer Health Auditor.
/// Detects harmful legacy/placebo BCD timer overrides (useplatformclock, useplatformtick,
/// disabledynamictick, tscsyncpolicy) and offers a backed-up one-click restore to Windows 11
/// native hardware Invariant TSC defaults. NEVER recommends enabling HPET/useplatformclock.
/// </summary>
public sealed class BcdAuditService
{
    private static readonly Regex KeyValueLineRegex = new(@"^\s*([a-zA-Z0-9_]+)\s+(.+?)\s*$", RegexOptions.Compiled);

    public async Task<BcdAuditReport> AuditCurrentAsync(CancellationToken ct = default)
    {
        var (exitCode, output) = await RunBcdeditAsync("/enum {current}", ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            bool accessDenied = !AdminHelper.IsElevated() ||
                                output.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                                output.Contains("Erişim engellendi", StringComparison.OrdinalIgnoreCase) ||
                                output.Contains("cannot be opened", StringComparison.OrdinalIgnoreCase) ||
                                output.Contains("açılamadı", StringComparison.OrdinalIgnoreCase);

            return new BcdAuditReport
            {
                Success = false,
                RequiresElevation = accessDenied,
                ProbeStatus = accessDenied ? SystemProbeStatus.ElevationRequired : SystemProbeStatus.Unavailable,
                IsHealthyNativeTsc = false,
                SummaryText = accessDenied
                    ? "BCD denetimi için yönetici (UAC) yetkisi gereklidir."
                    : $"bcdedit okunamadı (Kod {exitCode}).",
                RawOutput = output
            };
        }

        return ParseBcdEnumOutput(output);
    }

    /// <summary>
    /// Pure parser for `bcdedit /enum {current}` output (100% unit-testable across locales).
    /// </summary>
    public static BcdAuditReport ParseBcdEnumOutput(string output)
    {
        var findings = new List<BcdAuditFinding>();
        string hypervisor = "-";
        string nx = "-";
        string bootMenu = "-";
        int parsedKeyCount = 0;

        if (!string.IsNullOrWhiteSpace(output))
        {
            var lines = output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var m = KeyValueLineRegex.Match(line);
                if (!m.Success) continue;

                string key = m.Groups[1].Value.Trim().ToLowerInvariant();
                string val = m.Groups[2].Value.Trim();
                parsedKeyCount++;

                switch (key)
                {
                    case "hypervisorlaunchtype":
                        hypervisor = val;
                        break;
                    case "nx":
                        nx = val;
                        break;
                    case "bootmenupolicy":
                        bootMenu = val;
                        break;
                    case "useplatformclock":
                        if (IsTruthyBcdValue(val))
                        {
                            findings.Add(new BcdAuditFinding
                            {
                                Key = "useplatformclock",
                                RawValue = val,
                                Severity = "Warning",
                                Explanation = "useplatformclock=Yes Windows 11'i yavaş HPET zamanlayıcısına zorlar; doğal donanım Invariant TSC'ye göre yüksek DPC/giriş gecikmesi ve FPS düşüşüne neden olur."
                            });
                        }
                        break;
                    case "useplatformtick":
                        if (IsTruthyBcdValue(val))
                        {
                            findings.Add(new BcdAuditFinding
                            {
                                Key = "useplatformtick",
                                RawValue = val,
                                Severity = "Warning",
                                Explanation = "useplatformtick=Yes sentetik zamanlayıcıyı kapatıp eski platform tikini zorlar; modern Windows 11 çekirdeğinde gereksiz kesme yükü oluşturur."
                            });
                        }
                        break;
                    case "disabledynamictick":
                        if (IsTruthyBcdValue(val))
                        {
                            findings.Add(new BcdAuditFinding
                            {
                                Key = "disabledynamictick",
                                RawValue = val,
                                Severity = "Warning",
                                Explanation = "disabledynamictick=Yes boşta dinamik tik tasarrufunu engeller; dizüstü pillerde ve boşta CPU'da sürekli kesme uyanması yaratır."
                            });
                        }
                        break;
                    case "tscsyncpolicy":
                        findings.Add(new BcdAuditFinding
                        {
                            Key = "tscsyncpolicy",
                            RawValue = val,
                            Severity = "Info",
                            Explanation = $"Özel tscsyncpolicy ({val}) tanımlı; modern AMD/Intel işlemcilerde Windows 11 doğal Invariant TSC senkronizasyonunu otomatik yönetir."
                        });
                        break;
                }
            }
        }

        if (parsedKeyCount == 0)
        {
            return new BcdAuditReport
            {
                Success = false,
                RequiresElevation = false,
                ProbeStatus = SystemProbeStatus.ParseError,
                IsHealthyNativeTsc = false,
                SummaryText = "BCD çıktısı ayrıştırılamadı (beklenen anahtar/değer satırı bulunamadı).",
                RawOutput = output ?? string.Empty
            };
        }

        bool healthy = findings.Count == 0;
        string summary = healthy
            ? "Sağlıklı · Doğal Windows 11 Invariant TSC (zararlı zamanlayıcı zorlaması yok)"
            : $"{findings.Count} zararlı/gereksiz BCD zamanlayıcı geçersiz kılması bulundu — Doğal Windows 11 TSC varsayılanına döndürülmesi önerilir.";

        return new BcdAuditReport
        {
            Success = true,
            RequiresElevation = false,
            ProbeStatus = SystemProbeStatus.Confirmed,
            IsHealthyNativeTsc = healthy,
            HypervisorLaunchType = hypervisor,
            NxPolicy = nx,
            BootMenuPolicy = bootMenu,
            Findings = findings,
            SummaryText = summary,
            RawOutput = output ?? string.Empty
        };
    }

    /// <summary>
    /// Backs up the full BCD store via `bcdedit /export` first, then deletes ONLY the harmful
    /// timer overrides detected in the audit. Requires elevation; reboot needed to take effect.
    /// </summary>
    public async Task<(bool Success, string BackupFilePath, string Message)> RestoreNativeWindows11TscAsync(
        BcdAuditReport currentAudit,
        LiveConsoleLogger? console = null,
        CancellationToken ct = default)
    {
        if (!AdminHelper.IsElevated())
            return (false, "", "BCD varsayılanlarına dönmek için Yönetici (UAC) yetkisi gereklidir.");

        if (currentAudit.Findings.Count == 0)
            return (true, "", "BCD zaten doğal Windows 11 Invariant TSC varsayılanında.");

        SentinelPaths.EnsureDirectories();
        string bcdBackupFile = Path.Combine(
            SentinelPaths.RegistryBackupsDir,
            $"bcd_backup_{DateTime.Now:yyyyMMdd_HHmmss}.bcd");

        console?.Log(ConsoleLogLevel.Backup, "BCD-AUDIT", $"Tam BCD yedeği alınıyor -> {bcdBackupFile}");
        var (expEc, expOut) = await RunBcdeditAsync($"/export \"{bcdBackupFile}\"", ct).ConfigureAwait(false);
        if (expEc != 0)
        {
            console?.Log(ConsoleLogLevel.Error, "BCD-AUDIT", $"BCD yedekleme başarısız (Kod {expEc}): {expOut}");
            return (false, "", $"BCD yedeği alınamadığı için değişiklik iptal edildi: {expOut}");
        }

        foreach (var finding in currentAudit.Findings)
        {
            console?.Log(ConsoleLogLevel.Info, "BCD-AUDIT", $"Geçersiz kılma siliniyor: bcdedit /deletevalue {{current}} {finding.Key}");
            var (delEc, delOut) = await RunBcdeditAsync($"/deletevalue {{current}} {finding.Key}", ct).ConfigureAwait(false);
            if (delEc != 0)
            {
                console?.Log(ConsoleLogLevel.Warning, "BCD-AUDIT", $"Silme uyarısı ({finding.Key}, Kod {delEc}): {delOut}");
            }
        }

        console?.Log(ConsoleLogLevel.Success, "BCD-AUDIT", "BCD doğal Windows 11 Invariant TSC varsayılanına döndürüldü (yeniden başlatma gerekli).");
        return (true, bcdBackupFile, "BCD doğal Windows 11 Invariant TSC varsayılanına döndürüldü. Değişiklik yeniden başlatma sonrası etkinleşir.");
    }

    private static bool IsTruthyBcdValue(string val)
    {
        string v = val.Trim().ToLowerInvariant();
        return v is "yes" or "true" or "1" or "evet" or "ja" or "oui" or "sí";
    }

    private static async Task<(int ExitCode, string Output)> RunBcdeditAsync(string arguments, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "bcdedit.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, "bcdedit.exe başlatılamadı.");

            var stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            var stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return (proc.ExitCode, $"{stdout}\n{stderr}".Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

using System.Collections.Concurrent;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class V3BackupQueueAndSelectionTests
{
    [Fact]
    public void LiveConsoleLogger_EnforcesBounded2000LineRingBuffer_AndCategoryFilters()
    {
        var logger = new LiveConsoleLogger(maxLines: 2000);
        for (int i = 1; i <= 2500; i++)
        {
            var lvl = (i % 5) switch
            {
                0 => ConsoleLogLevel.Download,
                1 => ConsoleLogLevel.Install,
                2 => ConsoleLogLevel.Backup,
                3 => ConsoleLogLevel.Error,
                _ => ConsoleLogLevel.Info
            };
            logger.Log(lvl, $"JOB-{i}", $"Line #{i}");
        }

        Assert.Equal(2000, logger.Count);
        var all = logger.GetSnapshot();
        Assert.Equal("Line #501", all[0].Message);
        Assert.Equal("Line #2500", all[^1].Message);

        Assert.All(logger.GetSnapshot("Download"), e => Assert.True(e.Level is ConsoleLogLevel.Download or ConsoleLogLevel.Verify));
        Assert.All(logger.GetSnapshot("Install"), e => Assert.True(e.Level is ConsoleLogLevel.Install or ConsoleLogLevel.Success));
        Assert.All(logger.GetSnapshot("Backup"), e => Assert.Equal(ConsoleLogLevel.Backup, e.Level));
        Assert.All(logger.GetSnapshot("Error"), e => Assert.True(e.Level is ConsoleLogLevel.Warning or ConsoleLogLevel.Error));

        logger.Clear();
        Assert.Equal(0, logger.Count);
    }

    [Fact]
    public void DriverBackupService_ParsePnpUtilEnumDrivers_SupportsEnglishAndTurkishOutputs()
    {
        string sample = """
            Microsoft PnP Utility

            Published Name:     oem14.inf
            Original Name:      nv_dispi.inf
            Provider Name:      NVIDIA
            Class Name:         Display
            Class GUID:         {4d36e968-e325-11ce-bfc1-08002be10318}
            Driver Version:     11/28/2026 32.0.16.2147
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            Yayımlanan Ad:      oem22.inf
            Özgün Ad:           rt640x64.inf
            Sağlayıcı Adı:      Realtek
            Sınıf Adı:          Net
            Sınıf GUID'si:      {4d36e972-e325-11ce-bfc1-08002be10318}
            Sürücü Sürümü:      09/02/2024 1168.21.902.2024
            İmzalayan Adı:      Microsoft Windows Hardware Compatibility Publisher
            """;

        var parsed = DriverBackupService.ParsePnpUtilEnumDrivers(sample);
        Assert.Equal(2, parsed.Count);

        Assert.Equal("oem14.inf", parsed[0].PublishedInfName);
        Assert.Equal("nv_dispi.inf", parsed[0].OriginalInfName);
        Assert.Equal("NVIDIA", parsed[0].ProviderName);
        Assert.Equal("Display", parsed[0].DeviceClass);
        Assert.Equal("32.0.16.2147", parsed[0].DriverVersion);

        Assert.Equal("oem22.inf", parsed[1].PublishedInfName);
        Assert.Equal("rt640x64.inf", parsed[1].OriginalInfName);
        Assert.Equal("Realtek", parsed[1].ProviderName);
        Assert.Equal("Net", parsed[1].DeviceClass);
        Assert.Equal("1168.21.902.2024", parsed[1].DriverVersion);
    }

    [Fact]
    public async Task DriverBackupService_ManifestRoundTrip_Sha256Verify_Diff_AndSafeDelete()
    {
        string root = Path.Combine(Path.GetTempPath(), "sd_v3_test_" + Guid.NewGuid().ToString("N")[..8]);
        string snapDir = Path.Combine(root, "20261226-100000_unit");
        string subDir = Path.Combine(snapDir, "oem14_nv");
        Directory.CreateDirectory(subDir);

        try
        {
            string infPath = Path.Combine(subDir, "nv_dispi.inf");
            await File.WriteAllTextAsync(infPath, "[Version]\nSignature=\"$WINDOWS NT$\"\n");
            string sha = DriverBackupService.ComputeFileSha256(infPath);

            var manifest = new DriverBackupManifest
            {
                SnapshotId = "snap1234",
                Label = "before-gpu",
                MachineModel = "HP OMEN 17",
                BiosVersion = "F.25",
                OsBuild = "26300",
                DriverCount = 3,
                TotalBytes = 1024,
                Entries = new[]
                {
                    new DriverBackupManifestEntry
                    {
                        PublishedInfName = "oem14.inf",
                        OriginalInfName = "nv_dispi.inf",
                        Subfolder = "oem14_nv",
                        InfRelativePath = Path.Combine("oem14_nv", "nv_dispi.inf"),
                        DeviceName = "NVIDIA RTX 4070",
                        ProviderName = "NVIDIA",
                        DriverVersion = "32.0.16.2147",
                        InfSha256 = sha,
                        SizeBytes = 512
                    },
                    new DriverBackupManifestEntry
                    {
                        PublishedInfName = "oem22.inf",
                        OriginalInfName = "rt640x64.inf",
                        Subfolder = "oem22_rt",
                        InfRelativePath = Path.Combine("oem22_rt", "rt640x64.inf"),
                        DeviceName = "Realtek GbE",
                        ProviderName = "Realtek",
                        DriverVersion = "1168.20.0.1",
                        InfSha256 = "0000",
                        SizeBytes = 256
                    },
                    new DriverBackupManifestEntry
                    {
                        PublishedInfName = "oem99.inf",
                        OriginalInfName = "missing.inf",
                        Subfolder = "oem99_miss",
                        InfRelativePath = Path.Combine("oem99_miss", "missing.inf"),
                        DeviceName = "Removed Audio Device",
                        ProviderName = "Vendor",
                        DriverVersion = "1.0.0.0",
                        InfSha256 = "",
                        SizeBytes = 256
                    }
                }
            };

            string manifestPath = Path.Combine(snapDir, DriverBackupService.ManifestFileName);
            await DriverBackupService.WriteManifestAsync(manifestPath, manifest);

            var svc = new DriverBackupService();
            var list = svc.ListSnapshots(root);
            Assert.Single(list);
            Assert.Equal("before-gpu", list[0].Manifest.Label);

            var (verified, mismatched, missing) = DriverBackupService.VerifyManifestInfHashes(list[0]);
            Assert.Equal(1, verified);
            Assert.Equal(0, mismatched);
            Assert.Equal(2, missing);

            // Tamper with INF and confirm SHA-256 catches mismatch
            await File.AppendAllTextAsync(infPath, ";tampered");
            var (v2, m2, _) = DriverBackupService.VerifyManifestInfHashes(list[0]);
            Assert.Equal(0, v2);
            Assert.Equal(1, m2);

            // Installed-vs-Backup Diff check
            var installed = new[]
            {
                new InstalledDriver { DeviceName = "NVIDIA RTX 4070", InfName = "oem14.inf", DriverVersion = "32.0.16.2147" },
                new InstalledDriver { DeviceName = "Realtek GbE", InfName = "oem22.inf", DriverVersion = "1168.21.902.2024" }
            };
            var diffs = DriverBackupService.CompareSnapshotWithInstalled(manifest, installed);
            Assert.Equal(DriverRestoreComparisonStatus.SameVersion, diffs[0].Status);
            Assert.Equal(DriverRestoreComparisonStatus.DifferentVersionRestorable, diffs[1].Status);
            Assert.Equal(DriverRestoreComparisonStatus.MissingOnSystem, diffs[2].Status);

            // External raw INF folder import (no manifest)
            string extDir = Path.Combine(root, "external_raw");
            Directory.CreateDirectory(extDir);
            await File.WriteAllTextAsync(Path.Combine(extDir, "custom.inf"), "[Version]");
            var imported = svc.LoadSnapshotFromFolder(extDir, isExternal: true);
            Assert.NotNull(imported);
            Assert.True(imported!.IsExternalImport);
            Assert.Single(imported.Manifest.Entries);

            // Safety guardrail: DeleteSnapshot refuses folders without manifest, deletes valid snapshot
            Assert.False(DriverBackupService.DeleteSnapshot(extDir));
            Assert.True(Directory.Exists(extDir));
            Assert.True(DriverBackupService.DeleteSnapshot(snapDir));
            Assert.False(Directory.Exists(snapDir));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BackgroundOperationQueue_RunsDownloadsConcurrently_InstallsStrictlySequentially_AndSupportsRetry()
    {
        using var server = new DryRunLoopbackServer(payloadBytes: 256 * 1024, chunkDelayMs: 5);
        var console = new LiveConsoleLogger();
        using var queue = new BackgroundOperationQueue(console, new DriverBackupService(), maxConcurrentDownloads: 3);

        string tmpDir = Path.Combine(Path.GetTempPath(), "sd_qtest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);

        int activeInstalls = 0;
        int maxConcurrentInstalls = 0;
        var completedIds = new ConcurrentBag<string>();
        var tcsAll = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.JobUpdated += snap =>
        {
            if (snap.Stage == OperationJobStage.Completed)
            {
                completedIds.Add(snap.JobId);
                if (completedIds.Count >= 3) tcsAll.TrySetResult(true);
            }
        };

        try
        {
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                queue.EnqueueCustomJob($"Pkg-{idx}", "TestVendor", OperationJobKind.DryRunVerification, async (ctx, ct) =>
                {
                    string file = Path.Combine(tmpDir, $"pkg_{idx}.bin");
                    var (_, sha, bytes) = await ctx.DownloadFileWithProgressAsync(server.GetPackageUrl($"p{idx}.bin"), file, $"Pkg-{idx}", ct);
                    Assert.Equal(256 * 1024, bytes);
                    Assert.Equal(64, sha.Length);

                    await ctx.RunUnderInstallLockAsync(async innerCt =>
                    {
                        int cur = Interlocked.Increment(ref activeInstalls);
                        int prevMax;
                        do
                        {
                            prevMax = maxConcurrentInstalls;
                        } while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrentInstalls, cur, prevMax) != prevMax);

                        await Task.Delay(80, innerCt);
                        Interlocked.Decrement(ref activeInstalls);
                        return true;
                    }, ct);

                    ctx.Update(s => s with { Stage = OperationJobStage.Completed, ProgressPercent = 100 });
                });
            }

            var finished = await Task.WhenAny(tcsAll.Task, Task.Delay(15000));
            Assert.Same(tcsAll.Task, finished);
            Assert.Equal(1, maxConcurrentInstalls); // Strictly sequential install lock!

            // Failure + Retry test
            int attempt = 0;
            var retryTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            var retryJob = queue.EnqueueCustomJob("FlakyJob", "Test", OperationJobKind.DriverUpdate, async (ctx, ct) =>
            {
                int n = Interlocked.Increment(ref attempt);
                await Task.Delay(30, ct);
                if (n == 1) throw new InvalidOperationException("Simulated transient error");
                ctx.Update(s => s with { Stage = OperationJobStage.Completed, ProgressPercent = 100 });
            });

            queue.JobUpdated += snap =>
            {
                if (snap.JobId == retryJob.JobId && snap.Stage == OperationJobStage.Failed)
                    failTcs.TrySetResult(snap.ErrorMessage);
                if (snap.JobId == retryJob.JobId && snap.Stage == OperationJobStage.Completed)
                    retryTcs.TrySetResult(true);
            };

            string err = await failTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Simulated transient error", err);
            Assert.True(queue.RetryJob(retryJob.JobId));
            Assert.True(await retryTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            queue.ClearCompleted();
            Assert.Empty(queue.GetSnapshots());
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BackgroundOperationQueue_SupportsPauseResumeAndPerJobCancel()
    {
        var console = new LiveConsoleLogger();
        using var queue = new BackgroundOperationQueue(console, new DriverBackupService(), maxConcurrentDownloads: 2);

        queue.Pause();
        Assert.True(queue.IsPaused);

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var job1 = queue.EnqueueCustomJob("PausedJob", "Vendor", OperationJobKind.VendorDownload, async (ctx, ct) =>
        {
            started.TrySetResult(true);
            await Task.Delay(30, ct);
            ctx.Update(s => s with { Stage = OperationJobStage.Completed, ProgressPercent = 100 });
            finished.TrySetResult(true);
        });

        await Task.Delay(120);
        Assert.False(started.Task.IsCompleted); // Still paused!

        queue.Resume();
        Assert.False(queue.IsPaused);
        Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Cancel a long-running job
        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job2 = queue.EnqueueCustomJob("LongJob", "Vendor", OperationJobKind.DriverBackup, async (ctx, ct) =>
        {
            await Task.Delay(10000, ct);
        });
        queue.JobUpdated += snap =>
        {
            if (snap.JobId == job2.JobId && snap.Stage == OperationJobStage.Cancelled)
                cancelTcs.TrySetResult(true);
        };
        await Task.Delay(60);
        Assert.True(queue.CancelJob(job2.JobId));
        Assert.True(await cancelTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void AppSettings_V3Defaults_AutoBackupOn_MaxDownloads3_MinimizeToTrayOff()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.MinimizeToTray);
        Assert.True(defaults.AutoBackupBeforeInstall);
        Assert.Equal(3, defaults.ResolveMaxConcurrentDownloads());
        Assert.False(string.IsNullOrWhiteSpace(defaults.ResolveBackupRootDir()));
    }
}

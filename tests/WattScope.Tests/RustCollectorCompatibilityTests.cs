using System.Diagnostics;
using System.IO;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.UI.Services;
using Xunit;

namespace WattScope.Tests;

public sealed class RustCollectorCompatibilityTests
{
    private static string? FindRustCollectorExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(
                dir.FullName,
                "src",
                "WattScope.BackgroundService.Rs",
                "target",
                "release",
                "wattscope_background_service.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public async Task RustCollector_InteroperatesWithWpfIpcClientAndCSharpSqliteDatabase()
    {
        var rustExe = FindRustCollectorExe();
        if (rustExe is null)
        {
            // Skip gracefully if Rust release binary has not been built in this environment
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"wattscope_rs_compat_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var pipeName = $"WattScope.TestRs.{Guid.NewGuid():N}"[..32];

        Process? proc = null;
        try
        {
            proc = Process.Start(new ProcessStartInfo
            {
                FileName = rustExe,
                Arguments = $"--user-mode --isolated --pipe-name {pipeName} --data-dir \"{tempDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            Assert.NotNull(proc);

            await using var client = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);

            // Wait up to 8s for initial snapshot
            LiveSnapshotDto? snapshot = null;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                try
                {
                    snapshot = await client.GetLiveSnapshotAsync();
                    if (snapshot is not null)
                    {
                        break;
                    }
                }
                catch
                {
                }
                await Task.Delay(250);
            }

            Assert.NotNull(snapshot);
            Assert.NotNull(snapshot!.Breakdown);
            Assert.True(snapshot.Breakdown.PTotalWatts > 0.0, "Expected positive total system watts from Rust collector.");
            Assert.NotEmpty(snapshot.Breakdown.ComponentSamples);
            Assert.NotNull(snapshot.ActiveTariff);
            Assert.NotNull(snapshot.ServiceStatus);
            Assert.Equal("UserMode", snapshot.CollectorMode);

            var status = await client.GetServiceStatusAsync();
            Assert.NotNull(status);
            Assert.Equal("UserMode", status!.Mode);
            Assert.NotEmpty(status.ActiveProviders);

            var caps = await client.GetCapabilityMatrixAsync();
            Assert.NotEmpty(caps);

            // Wait for 1st SQLite batch flush (>5s) so samples_raw has rows
            await Task.Delay(5500);

            var timeline = await client.GetRecentTimelineAsync(new TimelineQuery(
                DateTimeOffset.UtcNow.AddMinutes(-10),
                DateTimeOffset.UtcNow.AddMinutes(1),
                TimelineResolution.Raw,
                500));
            Assert.NotNull(timeline);
            Assert.NotEmpty(timeline!.Buckets);

            var billing = await client.GetBillingSummaryAsync();
            Assert.NotNull(billing);
            Assert.False(string.IsNullOrWhiteSpace(billing!.TariffVersionId));

            var integrity = await client.TriggerIntegrityCheckAsync();
            Assert.NotNull(integrity);
            Assert.True(integrity!.Passed);

            Assert.True(await client.PauseMonitoringAsync());
            var pausedStatus = await client.GetServiceStatusAsync();
            Assert.True(pausedStatus?.IsMonitoringPaused);

            Assert.True(await client.ResumeMonitoringAsync());
            Assert.True(await client.SetSamplingProfileAsync(SamplingPolicy.Sec2));
            Assert.True(await client.ReloadConfigAsync());

            var backupPath = Path.Combine(tempDir, "backups", "ipc-test-backup.db");
            Assert.True(await client.ExportBackupAsync(backupPath));
            Assert.True(File.Exists(backupPath));

            Assert.True(await client.ShutdownServiceAsync());
            Assert.True(proc!.WaitForExit(5000), "Rust collector should exit cleanly on ShutdownService IPC.");
            Assert.True(File.Exists(Path.Combine(tempDir, "clean_shutdown.marker")));

            // Verify C# SqliteTelemetryDatabase reads the Rust-written SQLite DB cleanly
            await using var csDb = new SqliteTelemetryDatabase(
                Path.Combine(tempDir, "wattscope.db"),
                Path.Combine(tempDir, "backups"));
            await csDb.EnsureReadyForUiAsync();

            var csCheck = await csDb.RunIntegrityCheckAsync();
            Assert.True(csCheck.Passed);

            var csSettings = await csDb.LoadSettingsAsync();
            Assert.Equal(SamplingPolicy.Sec2, csSettings.SamplingPolicy);

            var csTariff = await csDb.GetActiveTariffAsync();
            Assert.NotNull(csTariff);
            Assert.True(csTariff!.Tiers.Count >= 4);

            var csTimeline = await csDb.GetTimelineAsync(new TimelineQuery(
                DateTimeOffset.UtcNow.AddMinutes(-10),
                DateTimeOffset.UtcNow.AddMinutes(1),
                TimelineResolution.Raw,
                500));
            Assert.NotEmpty(csTimeline.Buckets);
        }
        finally
        {
            if (proc is not null && !proc.HasExited)
            {
                try { proc.Kill(); } catch { }
            }
            proc?.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class FallbackAndLogIoTests
{
    [Fact]
    public async Task DatabaseReadOnlyOutage_SpoolsToJsonlFallback_AndIdempotentlyReplaysOnRecovery()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<CollectorOptions>(options =>
            {
                // Keep automatic background scan far out so the test deterministically drives RunOnceAsync().
                options.FallbackScanIntervalSeconds = 3600;
            });
        });

        await harness.InitializeAuthAsync();

        var device = new DeviceUpsertModel
        {
            DeviceId = "DEV_FALLBACK",
            DeviceName = "断库兜底验收读码器",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true
        };

        using (var createResp = await harness.PostJsonAsync(
            "/api/devices",
            device,
            HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        }

        await server.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5));
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_FALLBACK", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // 1. Send 2 normal barcodes and confirm they persist to SQLite.
        await server.SendAsciiAsync("NORMAL_01\r\nNORMAL_02\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var paged = await harness.GetJsonAsync(
                    "/api/logs/barcodes?deviceId=DEV_FALLBACK&page=1&pageSize=20",
                    HostJsonContext.Default.PagedResultBarcodeRecord);
                return paged.TotalCount == 2;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Initial 2 normal barcodes did not persist to SQLite.");

        string[] sqliteFiles =
        [
            harness.DatabasePath,
            harness.DatabasePath + "-wal",
            harness.DatabasePath + "-shm"
        ];

        string? capturedPendingFileName = null;
        byte[]? capturedPendingContent = null;
        SystemHealthSnapshot? degradedHealth = null;

        try
        {
            // 2. Simulate DB write outage by marking SQLite DB/WAL/SHM files ReadOnly.
            SetReadOnlyOnExistingFiles(sqliteFiles, readOnly: true);

            // 3. Send 10 barcodes during DB outage.
            for (var i = 1; i <= 10; i++)
            {
                await server.SendAsciiAsync($"OUTAGE_{i:D2}\r\n");
            }

            // 4. Wait for pipeline flush to spool pending_*.jsonl and health endpoint to report Degraded.
            await TestHostHarness.WaitUntilAsync(
                async () =>
                {
                    var pendingFiles = Directory.Exists(harness.FallbackDirectory)
                        ? Directory.GetFiles(harness.FallbackDirectory, "pending_*.jsonl")
                        : Array.Empty<string>();
                    if (pendingFiles.Length == 0)
                    {
                        return false;
                    }

                    // Ensure any newly created -wal/-shm sidecar files are also ReadOnly before probing health.
                    SetReadOnlyOnExistingFiles(sqliteFiles, readOnly: true);

                    var health = await harness.GetJsonAsync(
                        "/api/health",
                        HostJsonContext.Default.SystemHealthSnapshot,
                        harness.AnonymousClient);

                    return string.Equals(health.Status, "Degraded", StringComparison.Ordinal) &&
                           health.PendingFallbackCount >= 10;
                },
                TimeSpan.FromSeconds(10),
                failureMessage: "Expected fallback pending_*.jsonl and Degraded health snapshot with pendingFallbackCount >= 10.");

            var pendingDiskFiles = Directory.GetFiles(harness.FallbackDirectory, "pending_*.jsonl");
            Assert.NotEmpty(pendingDiskFiles);

            // Snapshot one pending file to additionally verify DB-level INSERT OR IGNORE idempotency on duplicate replay.
            capturedPendingFileName = Path.GetFileName(pendingDiskFiles[0]);
            capturedPendingContent = await File.ReadAllBytesAsync(pendingDiskFiles[0]);

            SetReadOnlyOnExistingFiles(sqliteFiles, readOnly: true);
            degradedHealth = await harness.GetJsonAsync(
                "/api/health",
                HostJsonContext.Default.SystemHealthSnapshot,
                harness.AnonymousClient);
            Assert.Equal("Degraded", degradedHealth.Status);
            Assert.True(degradedHealth.PendingFallbackCount >= 10);
        }
        finally
        {
            // 5. Restore DB writability.
            SetReadOnlyOnExistingFiles(sqliteFiles, readOnly: false);
        }

        // 6. Trigger IFallbackCompensationService.RunOnceAsync() twice (plus duplicate-file idempotency replay).
        var compensationService = harness.App.Services.GetRequiredService<IFallbackCompensationService>();

        var firstReplayInserted = await compensationService.RunOnceAsync();
        Assert.Equal(10, firstReplayInserted);

        // Second RunOnceAsync on empty fallback dir is safe and inserts 0.
        var secondReplayInserted = await compensationService.RunOnceAsync();
        Assert.Equal(0, secondReplayInserted);

        // Re-inject the exact same pending JSONL file (same event_uuid values) and run compensation again
        // to prove true SQLite INSERT OR IGNORE idempotency (zero duplicate rows).
        Assert.NotNull(capturedPendingFileName);
        Assert.NotNull(capturedPendingContent);
        await File.WriteAllBytesAsync(
            Path.Combine(harness.FallbackDirectory, capturedPendingFileName),
            capturedPendingContent);
        var idempotentReplayInserted = await compensationService.RunOnceAsync();
        Assert.Equal(0, idempotentReplayInserted);

        // 7. Verify all 12 barcodes exist in SQLite with ZERO duplicates, fallback dir is empty, and health is Healthy.
        var remainingPending = Directory.GetFiles(harness.FallbackDirectory, "pending_*.jsonl");
        Assert.Empty(remainingPending);

        var allBarcodes = await harness.GetAllBarcodesAsync(deviceId: "DEV_FALLBACK");
        Assert.Equal(12, allBarcodes.Count);
        Assert.Equal(12, allBarcodes.Select(static r => r.EventUuid).Distinct(StringComparer.Ordinal).Count());

        var expectedCodes = new HashSet<string>(StringComparer.Ordinal) { "NORMAL_01", "NORMAL_02" };
        for (var i = 1; i <= 10; i++)
        {
            expectedCodes.Add($"OUTAGE_{i:D2}");
        }

        Assert.True(expectedCodes.SetEquals(allBarcodes.Select(static r => r.Barcode)));

        var healthySnapshot = await harness.GetJsonAsync(
            "/api/health",
            HostJsonContext.Default.SystemHealthSnapshot,
            harness.AnonymousClient);
        Assert.True(healthySnapshot.DatabaseHealthy);
        Assert.Equal(0, healthySnapshot.PendingFallbackCount);
        Assert.Equal("Healthy", healthySnapshot.Status);

        // 8. Verify local device log file creation, listing, and download.
        var logWriter = harness.App.Services.GetRequiredService<IDeviceLogWriter>();
        await logWriter.FlushAsync();

        var logFiles = await harness.GetJsonAsync(
            "/api/logs/files?deviceId=DEV_FALLBACK",
            HostJsonContext.Default.ListLogFileEntry);
        var deviceLogFile = Assert.Single(logFiles, static f => f.FileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("DEV_FALLBACK", deviceLogFile.DeviceId);
        Assert.True(deviceLogFile.SizeBytes > 0);

        var downloadUrl = $"/api/logs/files/download?date={Uri.EscapeDataString(deviceLogFile.Date)}&name={Uri.EscapeDataString(deviceLogFile.FileName)}";
        using var downloadResp = await harness.Client.GetAsync(downloadUrl);
        Assert.Equal(HttpStatusCode.OK, downloadResp.StatusCode);
        var logContent = await downloadResp.Content.ReadAsStringAsync();
        Assert.Contains("NORMAL_01", logContent, StringComparison.Ordinal);
        Assert.Contains("OUTAGE_10", logContent, StringComparison.Ordinal);

        // 9. Verify health endpoint accurately detected the ReadOnly DB outage during steps 2-4.
        Assert.NotNull(degradedHealth);
        Assert.False(
            degradedHealth.DatabaseHealthy,
            $"GET /api/health falsely reported databaseHealthy=true (message='{degradedHealth.DatabaseMessage}') while SQLite files were ReadOnly and InsertBatchAsync was failing with SQLITE_READONLY.");
    }

    [Fact]
    public async Task RollingDeviceLogWriter_RotatesLogFiles_WhenExceedingConfiguredMaxSize()
    {
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<CollectorOptions>(options =>
            {
                options.LogMaxFileSizeMb = 1;
            });
        });

        await harness.InitializeAuthAsync();

        var logWriter = harness.App.Services.GetRequiredService<IDeviceLogWriter>();
        var payload = new string('X', 2000);
        var now = DateTimeOffset.Now;

        // Write ~1.3 MB of log lines (> 1 MB threshold) to trigger automatic rolling rotation.
        for (var i = 0; i < 650; i++)
        {
            await logWriter.WriteAsync(new DeviceLogWriteEntry(
                "DEV_ROLL",
                EventLogLevels.Info,
                "BARCODE",
                $"ROLL_{i:D4}_{payload}",
                now));
        }

        await logWriter.FlushAsync();

        var files = await harness.GetJsonAsync(
            "/api/logs/files?deviceId=DEV_ROLL",
            HostJsonContext.Default.ListLogFileEntry);

        Assert.True(files.Count >= 2, $"Expected rolled log files (>= 2), found {files.Count}.");
        Assert.Contains(files, static f => string.Equals(f.FileName, "DEV_ROLL.log", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(files, static f => string.Equals(f.FileName, "DEV_ROLL.1.log", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("..", "appsettings.json")]
    [InlineData("2026-12-25", @"..\..\appsettings.json")]
    [InlineData("2026-12-25", "../system.log")]
    [InlineData("bad-date", "test.log")]
    [InlineData("2026-12-25", "not-a-log.txt")]
    [InlineData("2026-12-25", @"..\\..\\data\\collector.db")]
    public async Task LogFileDownload_RejectsPathTraversalAndInvalidInputs_With400Or403(
        string date,
        string name)
    {
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        var url = $"/api/logs/files/download?date={Uri.EscapeDataString(date)}&name={Uri.EscapeDataString(name)}";
        using var response = await harness.Client.GetAsync(url);

        Assert.True(
            response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden,
            $"Expected 400 or 403 for date='{date}', name='{name}', but got {(int)response.StatusCode} ({response.StatusCode}).");
    }

    private static void SetReadOnlyOnExistingFiles(IEnumerable<string> paths, bool readOnly)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            var attrs = File.GetAttributes(path);
            var updated = readOnly
                ? attrs | FileAttributes.ReadOnly
                : attrs & ~FileAttributes.ReadOnly;
            File.SetAttributes(path, updated);
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class DatabaseConfigAndOomHardeningTests
{
    #region Dynamic Database Config API & Security Tests

    [Fact]
    public async Task DatabaseEndpoints_RejectUnauthenticatedRequests_With401()
    {
        await using var harness = await TestHostHarness.StartAsync();

        using (var getResp = await harness.AnonymousClient.GetAsync("/api/database/config"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, getResp.StatusCode);
        }

        using (var putResp = await harness.PutJsonAsync(
            "/api/database/config",
            new DatabaseConfigUpdateModel(),
            HostJsonContext.Default.DatabaseConfigUpdateModel,
            harness.AnonymousClient))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, putResp.StatusCode);
        }

        using (var testResp = await harness.PostJsonAsync(
            "/api/database/test",
            new DatabaseConfigUpdateModel(),
            HostJsonContext.Default.DatabaseConfigUpdateModel,
            harness.AnonymousClient))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, testResp.StatusCode);
        }

        using (var replayResp = await harness.AnonymousClient.PostAsync("/api/database/replay-fallback", content: null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);
        }
    }

    [Fact]
    public async Task DatabaseConfigApi_ValidatesInputs_MasksSecrets_PreservesAndClearsPassword()
    {
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        var configService = harness.App.Services.GetRequiredService<IRuntimeDatabaseConfigService>();

        // 1. GET /api/database/config returns SQLite WAL status and masked SQL Server fields.
        using (var initialResp = await harness.Client.GetAsync("/api/database/config"))
        {
            Assert.Equal(HttpStatusCode.OK, initialResp.StatusCode);
            var rawJson = await initialResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"sqlServerPassword\"", rawJson, StringComparison.OrdinalIgnoreCase);

            var view = JsonSerializer.Deserialize(rawJson, HostJsonContext.Default.DatabaseConfigView);
            Assert.NotNull(view);
            Assert.Equal("WAL", view.SqliteJournalMode);
            Assert.True(view.SqliteDatabaseSizeMb >= 0);
            Assert.False(string.IsNullOrWhiteSpace(view.SqliteDatabasePath));
            Assert.False(view.SqlServerEnabled);
        }

        // 2. Invalid table name (SQL injection) -> 400 Bad Request.
        using (var badTableResp = await harness.PutJsonAsync(
            "/api/database/config",
            new DatabaseConfigUpdateModel
            {
                SqlServerEnabled = false,
                SqlServerTableName = "dbo.T; DROP TABLE x--",
                SqlServerBatchSize = 100
            },
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badTableResp.StatusCode);
        }

        // 3. Invalid sqlServerBatchSize = 0 -> 400 Bad Request.
        using (var badBatchResp = await harness.PutJsonAsync(
            "/api/database/config",
            new DatabaseConfigUpdateModel
            {
                SqlServerEnabled = false,
                SqlServerTableName = "dbo.PANEL_TRACE",
                SqlServerBatchSize = 0
            },
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badBatchResp.StatusCode);
        }

        // 4. Valid save with password -> response NEVER leaks plaintext secret & masks to sqlServerHasPassword=true.
        var secretPassword = Guid.NewGuid().ToString("N");
        var saveModel = new DatabaseConfigUpdateModel
        {
            SqlServerEnabled = false,
            SqlServerHost = "192.0.2.10,1433",
            SqlServerDatabase = "DemoData",
            SqlServerUserId = "demo_writer",
            SqlServerPassword = secretPassword,
            SqlServerTableName = "dbo.DemoTrace",
            SqlServerBulkWriteMode = "SqlBulkCopy",
            SqlServerBatchSize = 120,
            SqlServerBatchFlushIntervalMs = 300,
            SqlServerCommandTimeoutSeconds = 30,
            GlobalIngestDedupWindowSeconds = 45,
            SqliteRetentionDays = 90,
            LogRetentionDays = 30
        };

        using (var saveResp = await harness.PutJsonAsync(
            "/api/database/config",
            saveModel,
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.OK, saveResp.StatusCode);
            var rawBody = await saveResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretPassword, rawBody, StringComparison.Ordinal);

            var savedView = JsonSerializer.Deserialize(rawBody, HostJsonContext.Default.DatabaseConfigView);
            Assert.NotNull(savedView);
            Assert.True(savedView.SqlServerHasPassword);
            Assert.Equal("192.0.2.10,1433", savedView.SqlServerHost);
            Assert.Equal("DemoData", savedView.SqlServerDatabase);
            Assert.Equal("dbo.DemoTrace", savedView.SqlServerTableName);
            Assert.Equal(45, savedView.GlobalIngestDedupWindowSeconds);
        }

        Assert.Equal(secretPassword, configService.Current.SqlServerPassword);

        // 5. Follow-up PUT with empty password & clearSqlServerPassword=false preserves stored password.
        var preserveModel = saveModel with
        {
            SqlServerPassword = string.Empty,
            ClearSqlServerPassword = false,
            GlobalIngestDedupWindowSeconds = 60
        };

        using (var preserveResp = await harness.PutJsonAsync(
            "/api/database/config",
            preserveModel,
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.OK, preserveResp.StatusCode);
            var rawBody = await preserveResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretPassword, rawBody, StringComparison.Ordinal);

            var preservedView = JsonSerializer.Deserialize(rawBody, HostJsonContext.Default.DatabaseConfigView);
            Assert.NotNull(preservedView);
            Assert.True(preservedView.SqlServerHasPassword);
            Assert.Equal(60, preservedView.GlobalIngestDedupWindowSeconds);
        }

        Assert.Equal(secretPassword, configService.Current.SqlServerPassword);

        // 6. Follow-up PUT with clearSqlServerPassword=true clears stored password.
        var clearModel = saveModel with
        {
            SqlServerPassword = string.Empty,
            ClearSqlServerPassword = true
        };

        using (var clearResp = await harness.PutJsonAsync(
            "/api/database/config",
            clearModel,
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
            var clearedView = await TestHostHarness.ReadJsonAsync(
                clearResp,
                HostJsonContext.Default.DatabaseConfigView);
            Assert.NotNull(clearedView);
            Assert.False(clearedView.SqlServerHasPassword);
        }

        Assert.Equal(string.Empty, configService.Current.SqlServerPassword);
    }

    [Fact]
    public async Task DatabaseConfig_HotReloadsGlobalDedupWindow_WithoutRestart()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        // Create device with DedupWindowSeconds = -1 (follow global, which starts at 0).
        var device = new DeviceUpsertModel
        {
            DeviceId = "DEV_HOT_DEDUP",
            DeviceName = "热生效去重测试读码器",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true,
            DedupWindowSeconds = -1,
            DedupWindowMs = 0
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
                var snap = await harness.GetJsonAsync("/api/devices/DEV_HOT_DEDUP", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // Hot-update globalIngestDedupWindowSeconds from 0 -> 30 via PUT /api/database/config (NO restart).
        using (var updateResp = await harness.PutJsonAsync(
            "/api/database/config",
            new DatabaseConfigUpdateModel
            {
                SqlServerEnabled = false,
                SqlServerTableName = "dbo.PANEL_TRACE",
                SqlServerBatchSize = 100,
                SqlServerBatchFlushIntervalMs = 500,
                SqlServerCommandTimeoutSeconds = 30,
                GlobalIngestDedupWindowSeconds = 30,
                SqliteRetentionDays = 90,
                LogRetentionDays = 30
            },
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
            var updated = await TestHostHarness.ReadJsonAsync(updateResp, HostJsonContext.Default.DatabaseConfigView);
            Assert.NotNull(updated);
            Assert.Equal(30, updated.GlobalIngestDedupWindowSeconds);
        }

        // Send the exact same barcode twice 50ms apart -> immediately deduplicated!
        await server.SendAsciiAsync("HOT_RELOAD_PANEL\r\n");
        await Task.Delay(50);
        await server.SendAsciiAsync("HOT_RELOAD_PANEL\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_HOT_DEDUP", HostJsonContext.Default.DeviceSnapshot);
                var rows = await harness.GetAllBarcodesAsync(deviceId: "DEV_HOT_DEDUP");
                return snap.TodayOkCount == 1 && snap.TodayDuplicateCount == 1 && rows.Count == 1;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected hot-reloaded globalIngestDedupWindowSeconds=30 to deduplicate immediately.");

        await Task.Delay(200);
        var finalRows = await harness.GetAllBarcodesAsync(deviceId: "DEV_HOT_DEDUP");
        Assert.Single(finalRows);
        Assert.Equal("HOT_RELOAD_PANEL", finalRows[0].Barcode);

        var finalSnap = await harness.GetJsonAsync("/api/devices/DEV_HOT_DEDUP", HostJsonContext.Default.DeviceSnapshot);
        Assert.Equal(1, finalSnap.TodayDuplicateCount);
    }

    [Fact]
    public async Task DatabaseConfig_PersistsAcrossHostRestart()
    {
        var sharedRoot = Path.Combine(Path.GetTempPath(), $"rc-persist-{Guid.NewGuid():N}");
        var accessKey = Guid.NewGuid().ToString("N");
        var secretPassword = Guid.NewGuid().ToString("N");

        try
        {
            // Host #1: initialize auth and persist runtime database config into SQLite.
            await using (var host1 = await TestHostHarness.StartAsync(
                existingTempRoot: sharedRoot,
                deleteTempRootOnDispose: false))
            {
                await host1.InitializeAuthAsync(accessKey);

                using var saveResp = await host1.PutJsonAsync(
                    "/api/database/config",
                    new DatabaseConfigUpdateModel
                    {
                        SqlServerEnabled = false,
                        SqlServerHost = "192.0.2.10,1433",
                        SqlServerDatabase = "DemoData",
                        SqlServerUserId = "demo_reader",
                        SqlServerPassword = secretPassword,
                        SqlServerTableName = "dbo.DemoTrace",
                        SqlServerBulkWriteMode = "MultiRowInsert",
                        SqlServerBatchSize = 80,
                        SqlServerBatchFlushIntervalMs = 250,
                        SqlServerCommandTimeoutSeconds = 20,
                        GlobalIngestDedupWindowSeconds = 45,
                        SqliteRetentionDays = 60,
                        LogRetentionDays = 14
                    },
                    HostJsonContext.Default.DatabaseConfigUpdateModel);

                Assert.Equal(HttpStatusCode.OK, saveResp.StatusCode);
            }

            // Host #2: boot fresh WebApplication against the same temp data directory.
            await using (var host2 = await TestHostHarness.StartAsync(
                existingTempRoot: sharedRoot,
                deleteTempRootOnDispose: false))
            {
                using var loginResp = await host2.LoginAsync(accessKey);
                Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

                using var getResp = await host2.Client.GetAsync("/api/database/config");
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                var rawJson = await getResp.Content.ReadAsStringAsync();
                Assert.DoesNotContain(secretPassword, rawJson, StringComparison.Ordinal);

                var view = JsonSerializer.Deserialize(rawJson, HostJsonContext.Default.DatabaseConfigView);
                Assert.NotNull(view);
                Assert.Equal("192.0.2.10,1433", view.SqlServerHost);
                Assert.Equal("DemoData", view.SqlServerDatabase);
                Assert.Equal("demo_reader", view.SqlServerUserId);
                Assert.True(view.SqlServerHasPassword);
                Assert.Equal("dbo.DemoTrace", view.SqlServerTableName);
                Assert.Equal("MultiRowInsert", view.SqlServerBulkWriteMode);
                Assert.Equal(80, view.SqlServerBatchSize);
                Assert.Equal(45, view.GlobalIngestDedupWindowSeconds);
                Assert.Equal(60, view.SqliteRetentionDays);
                Assert.Equal(14, view.LogRetentionDays);

                var runtimeService = host2.App.Services.GetRequiredService<IRuntimeDatabaseConfigService>();
                Assert.Equal(secretPassword, runtimeService.Current.SqlServerPassword);
            }
        }
        finally
        {
            TestHostHarness.DeleteDirectorySafe(sharedRoot);
        }
    }

    [Fact]
    public async Task DatabaseTestDraftEndpoint_TestsUnsavedDraftWithoutMutatingActiveConfig()
    {
        var spySink = new ConfigurableSpyTraceSink();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(spySink);
        });

        await harness.InitializeAuthAsync();

        var configService = harness.App.Services.GetRequiredService<IRuntimeDatabaseConfigService>();

        // Save a baseline config first.
        var savedPassword = Guid.NewGuid().ToString("N");
        using (var saveResp = await harness.PutJsonAsync(
            "/api/database/config",
            new DatabaseConfigUpdateModel
            {
                SqlServerEnabled = false,
                SqlServerHost = "198.51.100.10,1433",
                SqlServerDatabase = "DemoBase",
                SqlServerUserId = "demo_user",
                SqlServerPassword = savedPassword,
                SqlServerTableName = "dbo.DemoSaved",
                SqlServerBatchSize = 100,
                SqlServerBatchFlushIntervalMs = 500,
                SqlServerCommandTimeoutSeconds = 30,
                GlobalIngestDedupWindowSeconds = 15
            },
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.OK, saveResp.StatusCode);
        }

        // Send an UNSAVED draft to POST /api/database/test with sqlServerTableName = "dbo.DemoDraft".
        using (var testResp = await harness.PostJsonAsync(
            "/api/database/test",
            new DatabaseConfigUpdateModel
            {
                SqlServerEnabled = true,
                SqlServerHost = "198.51.100.20,1433",
                SqlServerDatabase = "DemoDraft",
                SqlServerUserId = "demo_user",
                SqlServerPassword = string.Empty,
                SqlServerTableName = "dbo.DemoDraft",
                SqlServerBatchSize = 50,
                SqlServerBatchFlushIntervalMs = 200,
                SqlServerCommandTimeoutSeconds = 15
            },
            HostJsonContext.Default.DatabaseConfigUpdateModel))
        {
            Assert.Equal(HttpStatusCode.OK, testResp.StatusCode);
            var testPayload = await TestHostHarness.ReadJsonAsync(
                testResp,
                HostJsonContext.Default.SqlServerTestResponse);
            Assert.NotNull(testPayload);
            Assert.True(testPayload.Healthy);
            Assert.Equal("dbo.DemoDraft", testPayload.TableName);
        }

        // Verify spy sink received the draft config (including inherited stored password),
        // while IRuntimeDatabaseConfigService.Current remained untouched.
        Assert.NotNull(spySink.LastTestedConfig);
        Assert.Equal("dbo.DemoDraft", spySink.LastTestedConfig.SqlServerTableName);
        Assert.Equal("198.51.100.20,1433", spySink.LastTestedConfig.SqlServerHost);
        Assert.Equal(savedPassword, spySink.LastTestedConfig.SqlServerPassword);

        Assert.Equal("dbo.DemoSaved", configService.Current.SqlServerTableName);
        Assert.Equal("198.51.100.10,1433", configService.Current.SqlServerHost);
        Assert.Equal(15, configService.Current.GlobalIngestDedupWindowSeconds);
    }

    [Fact]
    public async Task DatabaseReplayFallbackEndpoint_ReplaysSqlServerPendingRecordsAndClearsQueue()
    {
        var spySink = new ConfigurableSpyTraceSink();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.FallbackScanIntervalSeconds = 3600;
            });

            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(spySink);
        });

        await harness.InitializeAuthAsync();

        var spoolStore = harness.App.Services.GetRequiredService<ISqlServerFallbackSpoolStore>();
        var pendingBatch = Enumerable.Range(1, 6)
            .Select(i => new PanelTraceRecord
            {
                Id = Guid.NewGuid().ToString("D"),
                MainEqpId = "DEMO001",
                MainEqpName = "模拟主设备甲",
                SubEqpId = "DEMO001_CAM1",
                SubEqpName = "模拟进站读码器",
                DateTime = DateTimeOffset.UtcNow,
                LotId = "LOT_REPLAY",
                PanelId = $"MANUAL_REPLAY_{i:D2}",
                SliceType = "SLICE_A",
                TraceType = "TrackIn"
            })
            .ToList();

        await spoolStore.AppendBatchAsync(pendingBatch);
        Assert.Equal(6, await spoolStore.GetPendingRecordCountAsync());

        using var replayResp = await harness.Client.PostAsync("/api/database/replay-fallback", content: null);
        Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);

        var replayResult = await TestHostHarness.ReadJsonAsync(
            replayResp,
            HostJsonContext.Default.FallbackReplayResult);
        Assert.NotNull(replayResult);
        Assert.Equal(6, replayResult.SqlServerReplayed);
        Assert.Equal(0, replayResult.SqlServerRemaining);
        Assert.Equal(0, replayResult.SqliteRemaining);
        Assert.Equal(0, await spoolStore.GetPendingRecordCountAsync());
        Assert.Equal(6, spySink.ReplayedRecords.Count);
    }

    [Fact]
    public async Task SqlServerHotDisable_SpoolsQueuedRecords_AndSkipsNewRecords()
    {
        await using var harness = await TestHostHarness.StartAsync();
        var config = harness.App.Services.GetRequiredService<IRuntimeDatabaseConfigService>();
        var dispatcher = harness.App.Services.GetRequiredService<ISqlServerBatchDispatcher>();
        var spool = harness.App.Services.GetRequiredService<ISqlServerFallbackSpoolStore>();
        var settings = new DatabaseConfigUpdateModel
        {
            SqlServerEnabled = true,
            SqlServerHost = "127.0.0.1",
            SqlServerBatchSize = 10,
            SqlServerBatchFlushIntervalMs = 60000
        };
        await config.UpdateAsync(settings);
        Assert.True(dispatcher.IsEnabled);

        // Keep the first record queued until draining forces a flush under the new config.
        var queued = CreateTraceRecord("BEFORE_DISABLE");
        await dispatcher.EnqueueAsync(queued);
        await config.UpdateAsync(settings with { SqlServerEnabled = false });
        Assert.False(dispatcher.IsEnabled);
        await dispatcher.EnqueueAsync(CreateTraceRecord("AFTER_DISABLE"));
        await dispatcher.CompleteAndDrainAsync(TimeSpan.FromSeconds(5));

        var pending = Assert.Single(await spool.ListPendingFilesAsync());
        Assert.Equal(queued, Assert.Single(await spool.ReadFileAsync(pending.FilePath)));
    }

    [Fact]
    public async Task SqlServerHotDisable_DuringReplay_RetainsUnattemptedChunksUntilReenabled()
    {
        var sink = new BlockingSpyTraceSink();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options => options.FallbackScanIntervalSeconds = 3600);
            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(sink);
        });
        var config = harness.App.Services.GetRequiredService<IRuntimeDatabaseConfigService>();
        var worker = harness.App.Services.GetRequiredService<ISqlServerFallbackCompensationService>();
        var spool = harness.App.Services.GetRequiredService<ISqlServerFallbackSpoolStore>();
        var settings = new DatabaseConfigUpdateModel
        {
            SqlServerEnabled = true,
            SqlServerHost = "127.0.0.1",
            SqlServerBatchSize = 1
        };
        await config.UpdateAsync(settings);
        var records = new[] { CreateTraceRecord("A"), CreateTraceRecord("B"), CreateTraceRecord("C") };
        await spool.AppendBatchAsync(records);

        // A commits as the operator disables SQL. The sink skips the next chunk.
        var replay = worker.RunOnceAsync();
        try
        {
            await sink.FirstBatchEntered.WaitAsync(TimeSpan.FromSeconds(5));
            await config.UpdateAsync(settings with { SqlServerEnabled = false });
            sink.SubsequentResult = new ExternalSinkBatchResult(0, 0, 0);
        }
        finally
        {
            sink.Release();
        }

        Assert.Equal(1, await replay.WaitAsync(TimeSpan.FromSeconds(5)));
        var pending = Assert.Single(await spool.ListPendingFilesAsync());
        Assert.Equal(records[1..], await spool.ReadFileAsync(pending.FilePath));
        Assert.Equal(0, await worker.RunOnceAsync());
        Assert.Equal(2, await worker.GetPendingCountAsync());

        var health = harness.App.Services.GetRequiredService<ISystemHealthService>();
        var checksBefore = sink.HealthCheckCount;
        var disabled = await health.GetHealthAsync();
        Assert.False(disabled.SqlServerEnabled);
        Assert.Equal(2, disabled.SqlServerPendingFallbackCount);
        Assert.Equal("Degraded", disabled.Status);

        using (File.Open(pending.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var unreadable = await health.GetHealthAsync();
            Assert.Equal(-1, unreadable.SqlServerPendingFallbackCount);
            Assert.Equal("Degraded", unreadable.Status);
        }
        Assert.Equal(checksBefore, sink.HealthCheckCount);

        await config.UpdateAsync(settings);
        sink.SubsequentResult = null;
        Assert.Equal(2, await worker.RunOnceAsync());
        Assert.Empty(await spool.ListPendingFilesAsync());
        Assert.Equal(0, (await health.GetHealthAsync()).SqlServerPendingFallbackCount);
    }

    #endregion

    #region Full OOM Hardening Boundary Tests

    [Fact]
    public void DedupCacheHardCap_EvictsOldestEntriesAndNeverExceedsMaxEntries()
    {
        var dedup = new SlidingWindowBarcodeDeduplicator(
            Options.Create(new CollectorOptions { DedupCacheMaxEntries = 100 }));

        Assert.Equal(100, dedup.MaxEntries);

        var baseTime = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var longWindow = TimeSpan.FromMinutes(10);

        for (var i = 0; i < 300; i++)
        {
            var accepted = dedup.TryAccept(
                "DEV_CAP",
                $"BC_{i:D4}",
                isNoRead: false,
                baseTime.AddMilliseconds(i * 2),
                longWindow);
            Assert.True(accepted);
            Assert.True(
                dedup.Count <= 100,
                $"Dedup cache exceeded hard cap 100 at iteration {i} (Count={dedup.Count}).");
        }

        Assert.True(dedup.Count <= 100);

        // Newest entry (BC_0299) must still be retained and deduplicated within window.
        Assert.False(dedup.TryAccept("DEV_CAP", "BC_0299", isNoRead: false, baseTime.AddSeconds(1), longWindow));

        // Oldest entry (BC_0000) was evicted when cap hit, so re-submitting it is accepted.
        Assert.True(dedup.TryAccept("DEV_CAP", "BC_0000", isNoRead: false, baseTime.AddSeconds(1), longWindow));
        Assert.True(dedup.Count <= 100);
    }

    [Fact]
    public async Task SseBroadcasterHardCapAndTruncation_EvictsOldestSubscribersAndTruncatesOversizedPayloads()
    {
        var broadcaster = new RealtimeLogBroadcaster(
            NullLogger<RealtimeLogBroadcaster>.Instance,
            Options.Create(new CollectorOptions
            {
                MaxSseSubscribers = 3,
                MaxLogEntryChars = 256
            }));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var enumerators = new List<IAsyncEnumerator<RealtimeLogEvent>>(5);
        var pendingReads = new List<Task<bool>>(5);

        try
        {
            // Open 5 concurrent subscriptions (cap is 3).
            for (var i = 0; i < 5; i++)
            {
                var enumerator = broadcaster.SubscribeAsync(deviceId: null, cts.Token).GetAsyncEnumerator(cts.Token);
                enumerators.Add(enumerator);
                pendingReads.Add(enumerator.MoveNextAsync().AsTask());
            }

            // Oldest 2 subscriptions must be cleanly completed (MoveNextAsync returns false).
            var oldest0Completed = await pendingReads[0].WaitAsync(TimeSpan.FromSeconds(2));
            var oldest1Completed = await pendingReads[1].WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(oldest0Completed);
            Assert.False(oldest1Completed);

            Assert.True(
                broadcaster.ActiveSubscriberCount <= 3,
                $"Expected ActiveSubscriberCount <= 3, got {broadcaster.ActiveSubscriberCount}.");
            Assert.Equal(3, broadcaster.ActiveSubscriberCount);

            // Publish an oversized event (4,000-char Message, RawPayload, RawHex).
            var hugeMessage = new string('M', 4000);
            var hugePayload = new string('P', 4000);
            var hugeHex = new string('A', 4000);

            broadcaster.Publish(new RealtimeLogEvent
            {
                Kind = RealtimeLogKinds.Barcode,
                DeviceId = "DEV_OOM_SSE",
                NetworkZone = "测试区A-192.0.2.x",
                Level = EventLogLevels.Info,
                Category = "BARCODE",
                Message = hugeMessage,
                Barcode = "TRUNC_TEST",
                RawPayload = hugePayload,
                RawHex = hugeHex,
                IsNoRead = false,
                OccurredAt = DateTimeOffset.UtcNow
            });

            // All 3 surviving subscribers receive the truncated payload ending with "...[truncated]" and length <= 300.
            for (var i = 2; i < 5; i++)
            {
                var hasItem = await pendingReads[i].WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(hasItem);

                var received = enumerators[i].Current;
                Assert.EndsWith("...[truncated]", received.Message, StringComparison.Ordinal);
                Assert.True(received.Message.Length <= 300, $"Message length was {received.Message.Length}.");

                Assert.NotNull(received.RawHex);
                Assert.EndsWith("...[truncated]", received.RawHex, StringComparison.Ordinal);
                Assert.True(received.RawHex.Length <= 300, $"RawHex length was {received.RawHex.Length}.");

                Assert.NotNull(received.RawPayload);
                Assert.EndsWith("...[truncated]", received.RawPayload, StringComparison.Ordinal);
                Assert.True(received.RawPayload.Length <= 300, $"RawPayload length was {received.RawPayload.Length}.");
            }
        }
        finally
        {
            await cts.CancelAsync();
            foreach (var enumerator in enumerators)
            {
                await enumerator.DisposeAsync();
            }
        }

        Assert.Equal(0, broadcaster.ActiveSubscriberCount);
    }

    [Fact]
    public async Task RollingDeviceLogWriter_TruncatesOversizedMessagesWithTruncatedSuffix()
    {
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<CollectorOptions>(options =>
            {
                options.MaxLogEntryChars = 256;
            });
        });

        await harness.InitializeAuthAsync();

        var logWriter = harness.App.Services.GetRequiredService<IDeviceLogWriter>();
        var hugeMessage = "PREFIX_" + new string('Z', 3000);
        await logWriter.WriteAsync(new DeviceLogWriteEntry(
            "DEV_TRUNC_LOG",
            EventLogLevels.Info,
            "BARCODE",
            hugeMessage,
            DateTimeOffset.Now));

        await logWriter.FlushAsync();

        var logFiles = await harness.GetJsonAsync(
            "/api/logs/files?deviceId=DEV_TRUNC_LOG",
            HostJsonContext.Default.ListLogFileEntry);
        var fileEntry = Assert.Single(logFiles);

        var downloadUrl = $"/api/logs/files/download?date={Uri.EscapeDataString(fileEntry.Date)}&name={Uri.EscapeDataString(fileEntry.FileName)}";
        using var resp = await harness.Client.GetAsync(downloadUrl);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var content = await resp.Content.ReadAsStringAsync();
        var line = Assert.Single(
            content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            static l => l.Contains("PREFIX_", StringComparison.Ordinal));

        Assert.Contains("...[truncated]", line, StringComparison.Ordinal);
        Assert.True(
            line.Length < 400,
            $"Expected truncated log line length < 400 chars, got {line.Length}.");
    }

    [Fact]
    public async Task SqlServerBatchDispatcher_NonBlockingOverflowSpillsDirectlyToFallbackSpool()
    {
        var blockingSink = new BlockingSpyTraceSink();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.ChannelCapacity = 2;
                options.BatchSize = 2;
                options.BatchFlushIntervalMs = 50;
                options.FallbackScanIntervalSeconds = 3600;
            });

            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(blockingSink);
        });

        var dispatcher = harness.App.Services.GetRequiredService<ISqlServerBatchDispatcher>();
        var spoolStore = harness.App.Services.GetRequiredService<ISqlServerFallbackSpoolStore>();

        try
        {
            // 1. Enqueue 2 records so the single consumer pulls them as a batch and blocks inside InsertBatchAsync.
            for (var i = 1; i <= 2; i++)
            {
                await dispatcher.EnqueueAsync(CreateTraceRecord($"BLOCK_SEED_{i:D2}"));
            }

            await blockingSink.FirstBatchEntered.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. While sink is blocked, rapidly enqueue 15 records into ChannelCapacity=2:
            //    all EnqueueAsync calls MUST return promptly without deadlocking, and overflow spills to disk!
            var sw = Stopwatch.StartNew();
            for (var i = 1; i <= 15; i++)
            {
                await dispatcher.EnqueueAsync(CreateTraceRecord($"OVERFLOW_{i:D2}"));
            }

            sw.Stop();
            Assert.True(
                sw.Elapsed < TimeSpan.FromSeconds(3),
                $"Expected non-blocking overflow EnqueueAsync to complete quickly, took {sw.Elapsed.TotalSeconds:F2}s.");

            // 3. Before unblocking the sink, overflow records MUST already exist in fallback_sqlserver/pending_*.jsonl!
            var pendingFiles = Directory.GetFiles(harness.SqlServerFallbackDirectory, "pending_*.jsonl");
            Assert.NotEmpty(pendingFiles);

            var pendingCount = await spoolStore.GetPendingRecordCountAsync();
            Assert.True(
                pendingCount >= 13,
                $"Expected >= 13 overflow records spilled to fallback_sqlserver (15 enqueued - capacity 2), got {pendingCount}.");
        }
        finally
        {
            // Unblock sink so host teardown drains cleanly.
            blockingSink.Release();
        }
    }

    [Fact]
    public async Task HealthEndpoint_ReportsMemoryAndOomObservabilityMetrics()
    {
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        // Open an active SSE stream so we also verify activeSseClients >= 1.
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sseClient = harness.CreateExtraClient(shareCookies: true, timeout: Timeout.InfiniteTimeSpan);
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/api/logs/stream");
        using var sseResp = await sseClient.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);

        await using var stream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var greeting = await reader.ReadLineAsync(sseCts.Token);
        Assert.NotNull(greeting);

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync(
                    "/api/health",
                    HostJsonContext.Default.SystemHealthSnapshot,
                    harness.AnonymousClient);
                return snap.ActiveSseClients >= 1;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected GET /api/health to observe activeSseClients >= 1 while SSE stream is open.");

        var health = await harness.GetJsonAsync(
            "/api/health",
            HostJsonContext.Default.SystemHealthSnapshot,
            harness.AnonymousClient);

        Assert.True(health.WorkingSetMb > 0, $"Expected WorkingSetMb > 0, got {health.WorkingSetMb}.");
        Assert.True(health.ManagedHeapMb > 0, $"Expected ManagedHeapMb > 0, got {health.ManagedHeapMb}.");
        Assert.True(health.DedupCacheCapacity > 0, $"Expected DedupCacheCapacity > 0, got {health.DedupCacheCapacity}.");
        Assert.True(health.DedupCacheCount >= 0);
        Assert.True(health.DroppedLogCount >= 0);
        Assert.True(health.ActiveSseClients >= 1);

        await sseCts.CancelAsync();
    }

    #endregion

    private static PanelTraceRecord CreateTraceRecord(string panelId) => new()
    {
        Id = Guid.NewGuid().ToString("D"),
        MainEqpId = "DEMO001",
        MainEqpName = "模拟主设备甲",
        SubEqpId = "DEMO001_CAM1",
        SubEqpName = "模拟进站读码器",
        DateTime = DateTimeOffset.UtcNow,
        LotId = "LOT_OOM",
        PanelId = panelId,
        SliceType = "SLICE_A",
        TraceType = "TrackIn"
    };

    private sealed class ConfigurableSpyTraceSink : IExternalTraceSink
    {
        private readonly ConcurrentQueue<PanelTraceRecord> _replayed = new();
        private volatile RuntimeDatabaseConfig? _lastTestedConfig;

        public bool IsEnabled => true;
        public RuntimeDatabaseConfig? LastTestedConfig => _lastTestedConfig;
        public IReadOnlyCollection<PanelTraceRecord> ReplayedRecords => _replayed;

        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExternalSinkBatchResult> InsertBatchAsync(
            IReadOnlyList<PanelTraceRecord> batch,
            int dedupWindowSeconds,
            bool isReplay = false,
            CancellationToken ct = default)
        {
            if (isReplay)
            {
                foreach (var rec in batch)
                {
                    _replayed.Enqueue(rec);
                }
            }

            return Task.FromResult(new ExternalSinkBatchResult(batch.Count, batch.Count, 0));
        }

        public Task<(bool Healthy, string Message)> CheckHealthAsync(CancellationToken ct = default) =>
            Task.FromResult((true, "连接正常"));

        public Task<(bool Healthy, string Message)> TestConnectionAsync(
            RuntimeDatabaseConfig config,
            CancellationToken ct = default)
        {
            _lastTestedConfig = config;
            return Task.FromResult((true, $"草稿探测成功（目标表 {config.SqlServerTableName}）"));
        }
    }

    private sealed class BlockingSpyTraceSink : IExternalTraceSink
    {
        private readonly TaskCompletionSource _firstBatchEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;

        public bool IsEnabled => true;
        public Task FirstBatchEntered => _firstBatchEntered.Task;
        public ExternalSinkBatchResult? SubsequentResult { get; set; }
        public int HealthCheckCount { get; private set; }

        public void Release() => _releaseGate.TrySetResult();

        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task<ExternalSinkBatchResult> InsertBatchAsync(
            IReadOnlyList<PanelTraceRecord> batch,
            int dedupWindowSeconds,
            bool isReplay = false,
            CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _callCount) == 1)
            {
                _firstBatchEntered.TrySetResult();
                await _releaseGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else if (SubsequentResult is { } result)
            {
                return result;
            }

            return new ExternalSinkBatchResult(batch.Count, batch.Count, 0);
        }

        public Task<(bool Healthy, string Message)> CheckHealthAsync(CancellationToken ct = default)
        {
            HealthCheckCount++;
            return Task.FromResult((true, "连接正常"));
        }
    }
}

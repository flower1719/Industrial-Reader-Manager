using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Infrastructure.Persistence;
using ReaderCollector.Infrastructure.SqlServer;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class SqlServerBulkAndDedupTests
{
    private static readonly string[] ExpectedMesColumns =
    [
        "MAIN_EQP_ID",
        "MAIN_EQP_NAME",
        "SUB_EQP_ID",
        "SUB_EQP_NAME",
        "DATE_TIME",
        "LOT_ID",
        "PANEL_ID",
        "SLICE_TYPE",
        "TRACE_TYPE",
        "ID"
    ];

    #region SQL Server Infrastructure Unit Checks

    [Theory]
    [InlineData("dbo.PANEL_TRACE", "dbo", "PANEL_TRACE", "[dbo].[PANEL_TRACE]")]
    [InlineData("[dbo].[EQP_TRACE]", "dbo", "EQP_TRACE", "[dbo].[EQP_TRACE]")]
    [InlineData("PANEL_TRACE", "dbo", "PANEL_TRACE", "[dbo].[PANEL_TRACE]")]
    [InlineData("mes_prod.TRACE_V2", "mes_prod", "TRACE_V2", "[mes_prod].[TRACE_V2]")]
    public void SqlTableNameValidator_NormalizesValidTableNames(
        string input,
        string expectedSchema,
        string expectedTable,
        string expectedQuoted)
    {
        var parsed = SqlTableNameValidator.ParseAndValidate(input);
        Assert.Equal(expectedSchema, parsed.Schema);
        Assert.Equal(expectedTable, parsed.Table);
        Assert.Equal(expectedQuoted, parsed.QuotedName);
        Assert.Equal(expectedQuoted, SqlTableNameValidator.ValidateAndQuote(input));
    }

    [Theory]
    [InlineData("dbo.T; DROP TABLE x--")]
    [InlineData("dbo.T'")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[dbo.T")]
    [InlineData("dbo.[T")]
    [InlineData("dbo.T]")]
    [InlineData("a.b.c")]
    [InlineData("123BAD")]
    public void SqlTableNameValidator_RejectsInjectionAndMalformedNames(string invalidInput)
    {
        Assert.Throws<ArgumentException>(() => SqlTableNameValidator.ValidateAndQuote(invalidInput));
    }

    [Fact]
    public void PanelTraceDataReader_StreamsAllTenColumnsAndHonorsUseUtcDateTime()
    {
        var ts1 = new DateTimeOffset(2026, 12, 25, 8, 30, 45, 123, TimeSpan.FromHours(8));
        var ts2 = ts1.AddSeconds(5);
        var id1 = Guid.NewGuid().ToString("D");
        var id2 = Guid.NewGuid().ToString("D");

        var rows = new List<PanelTraceRecord>
        {
            new()
            {
                MainEqpId = "DEMO001",
                MainEqpName = "模拟主设备甲",
                SubEqpId = "DEMO001_CAM1",
                SubEqpName = "模拟进站读码器",
                DateTime = ts1,
                LotId = "DEMOA1",
                PanelId = "DEMO000001",
                SliceType = "SLICE_A",
                TraceType = "TrackIn",
                Id = id1
            },
            new()
            {
                MainEqpId = "DEMO002",
                MainEqpName = "模拟主设备乙",
                SubEqpId = "DEMO002_CAM2",
                SubEqpName = "模拟出站读码器",
                DateTime = ts2,
                LotId = "DEMOB2",
                PanelId = "DEMO000002",
                SliceType = "SLICE_B",
                TraceType = "TrackOut",
                Id = id2
            }
        };

        // 1. Local DateTime mode (UseUtcDateTime = false)
        using (var localReader = new PanelTraceDataReader(rows, useUtcDateTime: false))
        {
            Assert.Equal(10, localReader.FieldCount);
            Assert.True(localReader.HasRows);

            for (var i = 0; i < ExpectedMesColumns.Length; i++)
            {
                Assert.Equal(ExpectedMesColumns[i], localReader.GetName(i));
                Assert.Equal(i, localReader.GetOrdinal(ExpectedMesColumns[i]));
                Assert.Equal(i, localReader.GetOrdinal(ExpectedMesColumns[i].ToLowerInvariant()));
                Assert.Equal(i == 4 ? typeof(DateTime) : typeof(string), localReader.GetFieldType(i));
            }

            Assert.Throws<IndexOutOfRangeException>(() => localReader.GetOrdinal("NO_SUCH_COLUMN"));

            Assert.True(localReader.Read());
            for (var i = 0; i < 10; i++)
            {
                Assert.False(localReader.IsDBNull(i));
            }

            Assert.Equal("DEMO001", localReader.GetString(0));
            Assert.Equal("模拟主设备甲", localReader.GetString(1));
            Assert.Equal("DEMO001_CAM1", localReader.GetString(2));
            Assert.Equal("模拟进站读码器", localReader.GetString(3));
            Assert.Equal(ts1.LocalDateTime, localReader.GetDateTime(4));
            Assert.Equal(DateTimeKind.Local, localReader.GetDateTime(4).Kind);
            Assert.Equal("DEMOA1", localReader.GetString(5));
            Assert.Equal("DEMO000001", localReader.GetString(6));
            Assert.Equal("SLICE_A", localReader.GetString(7));
            Assert.Equal("TrackIn", localReader.GetString(8));
            Assert.Equal(id1, localReader.GetString(9));
            Assert.Equal(Guid.Parse(id1), localReader.GetGuid(9));

            Assert.True(localReader.Read());
            var values = new object[10];
            Assert.Equal(10, localReader.GetValues(values));
            Assert.Equal("DEMO002", values[0]);
            Assert.Equal("模拟主设备乙", values[1]);
            Assert.Equal("DEMO002_CAM2", values[2]);
            Assert.Equal("模拟出站读码器", values[3]);
            Assert.Equal(ts2.LocalDateTime, values[4]);
            Assert.Equal("DEMOB2", values[5]);
            Assert.Equal("DEMO000002", values[6]);
            Assert.Equal("SLICE_B", values[7]);
            Assert.Equal("TrackOut", values[8]);
            Assert.Equal(id2, values[9]);

            Assert.False(localReader.Read());
            Assert.False(localReader.NextResult());
        }

        // 2. UTC DateTime mode (UseUtcDateTime = true)
        using (var utcReader = new PanelTraceDataReader(rows, useUtcDateTime: true))
        {
            Assert.True(utcReader.Read());
            var utc1 = utcReader.GetDateTime(4);
            Assert.Equal(ts1.UtcDateTime, utc1);
            Assert.Equal(DateTimeKind.Utc, utc1.Kind);

            Assert.True(utcReader.Read());
            var utc2 = utcReader.GetDateTime(4);
            Assert.Equal(ts2.UtcDateTime, utc2);
            Assert.Equal(DateTimeKind.Utc, utc2.Kind);

            Assert.False(utcReader.Read());
        }

        // 3. Empty collection reports HasRows == false
        using var emptyReader = new PanelTraceDataReader(Array.Empty<PanelTraceRecord>());
        Assert.False(emptyReader.HasRows);
        Assert.False(emptyReader.Read());
    }

    [Fact]
    public void SqlServerTraceSink_SqlBuilders_IncludeTenColumnsDedupAndIdempotency()
    {
        var stageMergeSql = SqlServerTraceSink.BuildStageMergeSql("dbo.PANEL_TRACE");
        var multiRowSql = SqlServerTraceSink.BuildMultiRowInsertSql("[dbo].[PANEL_TRACE]", rowCount: 3);
        var ensureSchemaSql = SqlServerTraceSink.BuildEnsureSchemaSql("PANEL_TRACE");

        foreach (var col in ExpectedMesColumns)
        {
            Assert.Contains(col, stageMergeSql, StringComparison.Ordinal);
            Assert.Contains(col, multiRowSql, StringComparison.Ordinal);
            Assert.Contains(col, ensureSchemaSql, StringComparison.Ordinal);
        }

        // Both batch insert SQL generators must include intra-batch ROW_NUMBER dedup, ID idempotency, and DB time-window dedup.
        foreach (var sql in new[] { stageMergeSql, multiRowSql })
        {
            Assert.Contains("[dbo].[PANEL_TRACE]", sql, StringComparison.Ordinal);
            Assert.Contains("ROW_NUMBER() OVER (PARTITION BY SUB_EQP_ID, PANEL_ID", sql, StringComparison.Ordinal);
            Assert.Contains("t.ID = s.ID", sql, StringComparison.Ordinal);
            Assert.Contains("DATEADD(SECOND, -@dedupSec, s.DATE_TIME)", sql, StringComparison.Ordinal);
        }

        // Multi-row SQL includes parameter placeholders for all 3 rows x 10 columns.
        Assert.Contains("@p0_0", multiRowSql, StringComparison.Ordinal);
        Assert.Contains("@p2_9", multiRowSql, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlServerTraceSink.BuildMultiRowInsertSql("dbo.PANEL_TRACE", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SqlServerTraceSink.BuildMultiRowInsertSql("dbo.PANEL_TRACE", SqlServerTraceSink.MaxMultiRowChunkSize + 1));

        // Ensure-schema DDL creates table + nonclustered index idempotently.
        Assert.Contains("IF OBJECT_ID(N'[dbo].[PANEL_TRACE]', N'U') IS NULL", ensureSchemaSql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE [dbo].[PANEL_TRACE]", ensureSchemaSql, StringComparison.Ordinal);
        Assert.Contains("IX_PANEL_TRACE_SUB_PANEL_TIME", ensureSchemaSql, StringComparison.Ordinal);
    }

    #endregion

    #region True Bulk Batch Ingestion + 10-Column MES Mapping + NoRead Exclusion

    [Fact]
    public async Task BulkBatchIngestion_BatchesValidBarcodesWithExactTenColumnMapping_AndExcludesNoRead()
    {
        var spySink = new SpyExternalTraceSink();
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.BatchSize = 50;
                options.BatchFlushIntervalMs = 250;
                options.SkipNoRead = true;
            });

            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(spySink);
        });

        await harness.InitializeAuthAsync();

        var device = new DeviceUpsertModel
        {
            DeviceId = "DEMO001_CAM1",
            DeviceName = "模拟进站读码器",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true,
            MainEqpId = "DEMO001",
            MainEqpName = "模拟主设备甲",
            TraceType = "TrackIn",
            SliceType = "SLICE_A",
            DefaultLotId = "DEMOA1",
            DedupWindowSeconds = 60,
            NoReadTokens = "NoRead"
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
                var snap = await harness.GetJsonAsync("/api/devices/DEMO001_CAM1", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // Send 25 unique barcodes + 3 NoRead frames rapidly in a tight burst so they aggregate into batches.
        var burstBuilder = new StringBuilder();
        var expectedPanels = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i <= 25; i++)
        {
            var panel = $"PANEL_MES_{i:D2}";
            expectedPanels.Add(panel);
            burstBuilder.Append(panel).Append("\r\n");

            if (i is 5 or 15 or 25)
            {
                burstBuilder.Append("NoRead\r\n");
            }
        }

        await server.SendAsciiAsync(burstBuilder.ToString());

        // Wait for both SQLite (28 total = 25 OK + 3 NoRead) and SQL Server spy sink (25 OK, 0 NoRead).
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var paged = await harness.GetJsonAsync(
                    "/api/logs/barcodes?deviceId=DEMO001_CAM1&page=1&pageSize=1",
                    HostJsonContext.Default.PagedResultBarcodeRecord);
                return paged.TotalCount == 28 && spySink.TotalRecordsReceived == 25;
            },
            TimeSpan.FromSeconds(10),
            failureMessage: $"Expected 28 SQLite records and 25 SQL Server records (actual sink={spySink.TotalRecordsReceived}).");

        // Wait an extra flush interval to confirm no stray/NoRead records arrive at SQL Server sink.
        await Task.Delay(350);

        var sinkRecords = spySink.GetAllRecords();
        var batches = spySink.GetBatches();

        // 1. All 25 valid barcodes arrived and ZERO NoRead records were dispatched to SQL Server.
        Assert.Equal(25, sinkRecords.Count);
        Assert.DoesNotContain(sinkRecords, static r => string.Equals(r.PanelId, "NoRead", StringComparison.OrdinalIgnoreCase));
        Assert.True(expectedPanels.SetEquals(sinkRecords.Select(static r => r.PanelId)));

        // 2. Prove TRUE bulk batching (NOT 25 row-by-row calls!).
        Assert.True(
            batches.Count < 10,
            $"Expected batched SQL Server writes (< 10 calls for 25 records), but observed {batches.Count} calls.");
        Assert.Contains(batches, static b => b.Records.Count > 1);
        Assert.All(batches, static b => Assert.False(b.IsReplay));

        // 3. Verify exact 10-column MES mapping & 36-char lowercase hyphenated GUID ID on every single record.
        Assert.All(sinkRecords, r =>
        {
            Assert.Equal("DEMO001", r.MainEqpId);
            Assert.Equal("模拟主设备甲", r.MainEqpName);
            Assert.Equal("DEMO001_CAM1", r.SubEqpId);
            Assert.Equal("模拟进站读码器", r.SubEqpName);
            Assert.Equal("DEMOA1", r.LotId);
            Assert.Equal("SLICE_A", r.SliceType);
            Assert.Equal("TrackIn", r.TraceType);
            Assert.NotEqual(default, r.DateTime);
            Assert.Equal(60, r.EffectiveDedupWindowSeconds);

            Assert.Equal(36, r.Id.Length);
            Assert.True(Guid.TryParseExact(r.Id, "D", out _), $"ID '{r.Id}' is not a valid hyphenated GUID.");
            Assert.Equal(r.Id.ToLowerInvariant(), r.Id);
        });

        // 4. Confirm local SQLite preserved all 28 records including the 3 NoRead frames for yield metrics.
        var sqliteBarcodes = await harness.GetAllBarcodesAsync(deviceId: "DEMO001_CAM1");
        Assert.Equal(28, sqliteBarcodes.Count);
        Assert.Equal(3, sqliteBarcodes.Count(static r => r.IsNoRead));
        Assert.Equal(25, sqliteBarcodes.Count(static r => !r.IsNoRead));
    }

    [Fact]
    public async Task IgnoreNoRead_FiltersOnlySelectedReaderBeforeStatisticsLogsSseAndBothDatabases()
    {
        await using var continuous = await VirtualTcpReaderServer.StartNewAsync();
        await using var triggered = await VirtualTcpReaderServer.StartNewAsync();
        var sink = new SpyExternalTraceSink();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.SkipNoRead = false; // The global SQL filter must not mask a device filter bug.
                options.BatchSize = 1;
            });
            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(sink);
        });
        await harness.InitializeAuthAsync();
        var reader = new DeviceUpsertModel
        {
            DeviceId = "CONTINUOUS", DeviceName = "常驻读码器", Host = "127.0.0.1", Port = continuous.Port,
            NoReadTokens = "NoRead,NR,NG", IgnoreNoRead = true
        };
        var other = reader with
        {
            DeviceId = "TRIGGERED", DeviceName = "触发读码器", Port = triggered.Port, IgnoreNoRead = false
        };
        using var import = await harness.PostJsonAsync("/api/devices/import",
            new ImportDevicesRequest([reader, other]), HostJsonContext.Default.ImportDevicesRequest);
        var result = await TestHostHarness.ReadJsonAsync(import, HostJsonContext.Default.DeviceImportResult);
        Assert.NotNull(result);
        Assert.Equal(2, result.Imported);
        var timeout = TimeSpan.FromSeconds(5);
        await continuous.WaitForClientConnectedAsync(timeout);
        await triggered.WaitForClientConnectedAsync(timeout);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await harness.Client.GetAsync("/api/logs/stream?deviceId=CONTINUOUS",
            HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        using var sse = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var broadcaster = harness.App.Services.GetRequiredService<IRealtimeLogBroadcaster>();
        await TestHostHarness.WaitUntilAsync(() => Task.FromResult(broadcaster.ActiveSubscriberCount == 1), timeout);

        // The valid trailing code is a fence for the preceding idle frames on each TCP stream.
        const string idle = "NR\r\nnr\r\nNoRead\r\nng\r\n";
        await continuous.SendAsciiAsync(idle + "NR-BOARD-01\r\n");
        await triggered.SendAsciiAsync(idle + "BOARD-02\r\n");
        RealtimeLogEvent? firstBarcode = null;
        while (await sse.ReadLineAsync(cts.Token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var evt = JsonSerializer.Deserialize(line.AsSpan(6), HostJsonContext.Default.RealtimeLogEvent);
            if (evt?.Kind != RealtimeLogKinds.Barcode) continue;
            firstBarcode = evt;
            break;
        }
        Assert.NotNull(firstBarcode);
        Assert.Equal("NR-BOARD-01", firstBarcode.Barcode);
        Assert.False(firstBarcode.IsNoRead);

        await TestHostHarness.WaitUntilAsync(async () =>
            (await harness.GetAllBarcodesAsync()).Any(r => r.Barcode == "BOARD-02") &&
            (await harness.GetAllBarcodesAsync()).Any(r => r.Barcode == "NR-BOARD-01") &&
            sink.TotalRecordsReceived >= 6, timeout);
        var snapshot = await harness.GetJsonAsync("/api/devices/CONTINUOUS", HostJsonContext.Default.DeviceSnapshot);
        Assert.True(snapshot.IgnoreNoRead);
        Assert.Equal(1, snapshot.TodayOkCount);
        Assert.Equal(0, snapshot.TodayNoReadCount);
        Assert.Equal(0, snapshot.TodayDuplicateCount);
        Assert.Equal(100, snapshot.ReadRatePercent);
        Assert.Equal("NR-BOARD-01", snapshot.LastBarcode);
        Assert.Equal("NR-BOARD-01", Assert.Single(await harness.GetAllBarcodesAsync("CONTINUOUS")).Barcode);
        Assert.Equal(4, (await harness.GetAllBarcodesAsync("TRIGGERED")).Count(r => r.IsNoRead));
        var sql = sink.GetAllRecords();
        Assert.Equal("NR-BOARD-01", Assert.Single(sql, r => r.SubEqpId == "CONTINUOUS").PanelId);
        Assert.Equal(5, sql.Count(r => r.SubEqpId == "TRIGGERED"));

        await harness.App.Services.GetRequiredService<IDeviceLogWriter>().FlushAsync();
        var files = await harness.GetJsonAsync("/api/logs/files?deviceId=CONTINUOUS", HostJsonContext.Default.ListLogFileEntry);
        var logs = await Task.WhenAll(files.Select(f =>
            harness.Client.GetStringAsync($"/api/logs/files/download?date={f.Date}&name={f.FileName}")));
        var barcodeLines = logs.SelectMany(log => log.Split('\n')).Where(line => line.Contains("[BARCODE]", StringComparison.Ordinal));
        Assert.Contains("NR-BOARD-01", Assert.Single(barcodeLines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task IgnoreNoRead_HotSwitchAndExportImportRetainTheSameTcpConnection()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();
        var legacyJson = $$"""
            {"deviceId":"READER","deviceName":"常驻","host":"127.0.0.1","port":{{server.Port}},
             "isEnabled":true,"tailDelimiter":"\\r\\n","noReadTokens":"NoRead,NR,NG"}
            """;
        using var content = new StringContent(legacyJson, Encoding.UTF8, "application/json");
        using var create = await harness.Client.PostAsync("/api/devices", content);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var legacy = await TestHostHarness.ReadJsonAsync(create, HostJsonContext.Default.DeviceSnapshot);
        Assert.NotNull(legacy);
        Assert.True(legacy.IsEnabled);
        Assert.False(legacy.IgnoreNoRead);
        var timeout = TimeSpan.FromSeconds(5);
        await server.WaitForClientConnectedAsync(timeout);
        var originalSocket = server.LatestClientSocket;
        var original = Assert.Single(await harness.GetJsonAsync("/api/devices/export", HostJsonContext.Default.ListDeviceUpsertModel));
        Assert.False(original.IgnoreNoRead);

        async Task SendAndWaitAsync(string code)
        {
            await server.SendAsciiAsync($"NR\r\n{code}\r\n");
            await TestHostHarness.WaitUntilAsync(async () =>
                (await harness.GetAllBarcodesAsync("READER")).Any(r => r.Barcode == code), timeout);
            Assert.Equal(1, server.TotalAcceptedConnections);
            Assert.Same(originalSocket, server.LatestClientSocket);
        }

        await SendAndWaitAsync("BEFORE");
        using var enable = await harness.PutJsonAsync("/api/devices/READER",
            original with { IgnoreNoRead = true }, HostJsonContext.Default.DeviceUpsertModel);
        enable.EnsureSuccessStatusCode();
        await SendAndWaitAsync("FILTERED");
        var saved = Assert.Single(await harness.GetJsonAsync("/api/devices/export", HostJsonContext.Default.ListDeviceUpsertModel));
        Assert.True(saved.IgnoreNoRead);
        Assert.Single(await harness.GetAllBarcodesAsync("READER"), r => r.IsNoRead);

        using var disable = await harness.PutJsonAsync("/api/devices/READER", original, HostJsonContext.Default.DeviceUpsertModel);
        disable.EnsureSuccessStatusCode();
        await SendAndWaitAsync("RESTORED");
        Assert.Equal(2, (await harness.GetAllBarcodesAsync("READER")).Count(r => r.IsNoRead));

        using var import = await harness.PostJsonAsync("/api/devices/import",
            new ImportDevicesRequest([saved], OverwriteExisting: true), HostJsonContext.Default.ImportDevicesRequest);
        var result = await TestHostHarness.ReadJsonAsync(import, HostJsonContext.Default.DeviceImportResult);
        Assert.NotNull(result);
        Assert.Equal(1, result.Updated);
        await SendAndWaitAsync("REIMPORTED");
        var snapshot = await harness.GetJsonAsync("/api/devices/READER", HostJsonContext.Default.DeviceSnapshot);
        Assert.True(snapshot.IgnoreNoRead);
        Assert.Equal(4, snapshot.TodayOkCount);
        Assert.Equal(2, snapshot.TodayNoReadCount);
        Assert.Equal(6, (await harness.GetAllBarcodesAsync("READER")).Count);
    }

    #endregion

    #region Configurable N-Second Sliding Window Deduplication

    [Fact]
    public async Task SlidingWindowDedup_InterleavedABA_SuppressesWithinWindowAndAcceptsAfterExpiry()
    {
        var spySink = new SpyExternalTraceSink();
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.BatchSize = 50;
                options.BatchFlushIntervalMs = 50;
                options.SkipNoRead = true;
            });

            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(spySink);
        });

        await harness.InitializeAuthAsync();

        var device = new DeviceUpsertModel
        {
            DeviceId = "DEV_SLIDE_2S",
            DeviceName = "2秒滑动窗去重测试设备",
            NetworkZone = "测试区B-198.51.100.x",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true,
            DedupWindowSeconds = 2,
            DedupWindowMs = 0
        };

        using (var resp = await harness.PostJsonAsync("/api/devices", device, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        await server.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5));
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_SLIDE_2S", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // Send interleaved A -> B -> A within 2-second window.
        await server.SendAsciiAsync("PANEL_A\r\n");
        await Task.Delay(50);
        await server.SendAsciiAsync("PANEL_B\r\n");
        await Task.Delay(50);
        await server.SendAsciiAsync("PANEL_A\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_SLIDE_2S", HostJsonContext.Default.DeviceSnapshot);
                var sqlite = await harness.GetAllBarcodesAsync(deviceId: "DEV_SLIDE_2S");
                return snap.TodayOkCount == 2 &&
                       snap.TodayDuplicateCount == 1 &&
                       sqlite.Count == 2 &&
                       spySink.TotalRecordsReceived == 2;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected interleaved A->B->A to suppress 2nd PANEL_A in both SQLite and SQL Server sink.");

        var beforeExpirySqlite = await harness.GetAllBarcodesAsync(deviceId: "DEV_SLIDE_2S");
        Assert.Equal(2, beforeExpirySqlite.Count);
        Assert.Single(beforeExpirySqlite, static r => r.Barcode == "PANEL_A");
        Assert.Single(beforeExpirySqlite, static r => r.Barcode == "PANEL_B");

        var beforeExpirySink = spySink.GetAllRecords();
        Assert.Equal(2, beforeExpirySink.Count);
        Assert.Single(beforeExpirySink, static r => r.PanelId == "PANEL_A");
        Assert.Single(beforeExpirySink, static r => r.PanelId == "PANEL_B");

        // Sleep past the 2-second sliding window (2300ms > 2000ms) and send PANEL_A again -> must be accepted!
        await Task.Delay(2300);
        await server.SendAsciiAsync("PANEL_A\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_SLIDE_2S", HostJsonContext.Default.DeviceSnapshot);
                var sqlite = await harness.GetAllBarcodesAsync(deviceId: "DEV_SLIDE_2S");
                return snap.TodayOkCount == 3 &&
                       snap.TodayDuplicateCount == 1 &&
                       sqlite.Count == 3 &&
                       spySink.TotalRecordsReceived == 3;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected PANEL_A after 2.3s window expiry to be accepted by both SQLite and SQL Server sink.");

        var afterExpirySqlite = await harness.GetAllBarcodesAsync(deviceId: "DEV_SLIDE_2S");
        Assert.Equal(2, afterExpirySqlite.Count(static r => r.Barcode == "PANEL_A"));
        Assert.Equal(2, spySink.GetAllRecords().Count(static r => r.PanelId == "PANEL_A"));
    }

    [Fact]
    public async Task SlidingWindowDedup_CrossDeviceIsolation_AcceptsSamePanelOnTwoReadersSimultaneously()
    {
        var spySink = new SpyExternalTraceSink();
        await using var server1 = await VirtualTcpReaderServer.StartNewAsync();
        await using var server2 = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.BatchSize = 50;
                options.BatchFlushIntervalMs = 50;
                options.SkipNoRead = true;
            });

            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(spySink);
        });

        await harness.InitializeAuthAsync();

        var reader1 = new DeviceUpsertModel
        {
            DeviceId = "SUB_READER_01",
            DeviceName = "投板读码器1",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = server1.Port,
            IsEnabled = true,
            DedupWindowSeconds = 30
        };

        var reader2 = new DeviceUpsertModel
        {
            DeviceId = "SUB_READER_02",
            DeviceName = "收板读码器2",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = server2.Port,
            IsEnabled = true,
            DedupWindowSeconds = 30
        };

        using (var r1 = await harness.PostJsonAsync("/api/devices", reader1, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        }

        using (var r2 = await harness.PostJsonAsync("/api/devices", reader2, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
        }

        await Task.WhenAll(
            server1.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5)),
            server2.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5)));

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var s1 = await harness.GetJsonAsync("/api/devices/SUB_READER_01", HostJsonContext.Default.DeviceSnapshot);
                var s2 = await harness.GetJsonAsync("/api/devices/SUB_READER_02", HostJsonContext.Default.DeviceSnapshot);
                return s1.State == ReaderConnectionState.Connected && s2.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // Both readers scan the exact same SHARED_PANEL simultaneously -> dedup key is (SUB_EQP_ID, PANEL_ID), so BOTH must succeed!
        await Task.WhenAll(
            server1.SendAsciiAsync("SHARED_PANEL\r\n"),
            server2.SendAsciiAsync("SHARED_PANEL\r\n"));

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var sqlite = await harness.GetAllBarcodesAsync();
                return sqlite.Count == 2 && spySink.TotalRecordsReceived == 2;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected SHARED_PANEL scanned by two distinct devices to be accepted for both.");

        var snap1 = await harness.GetJsonAsync("/api/devices/SUB_READER_01", HostJsonContext.Default.DeviceSnapshot);
        var snap2 = await harness.GetJsonAsync("/api/devices/SUB_READER_02", HostJsonContext.Default.DeviceSnapshot);
        Assert.Equal(1, snap1.TodayOkCount);
        Assert.Equal(0, snap1.TodayDuplicateCount);
        Assert.Equal(1, snap2.TodayOkCount);
        Assert.Equal(0, snap2.TodayDuplicateCount);

        var sinkRecords = spySink.GetAllRecords();
        Assert.Single(sinkRecords, static r => r.SubEqpId == "SUB_READER_01" && r.PanelId == "SHARED_PANEL");
        Assert.Single(sinkRecords, static r => r.SubEqpId == "SUB_READER_02" && r.PanelId == "SHARED_PANEL");
    }

    [Fact]
    public async Task SlidingWindowDedup_GlobalDefaultVsPerDeviceOverride_RespectsMinusOneAndZero()
    {
        await using var serverA = await VirtualTcpReaderServer.StartNewAsync();
        await using var serverB = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync(
            extraArgs: ["--Collector:IngestDedupWindowSeconds=30"]);

        await harness.InitializeAuthAsync();

        // Device A follows global 30s dedup (-1); Device B explicitly disables dedup (0).
        var deviceA = new DeviceUpsertModel
        {
            DeviceId = "DEV_FOLLOW_GLOBAL",
            DeviceName = "跟随全局30秒去重",
            NetworkZone = "测试区C-NAT",
            Host = "127.0.0.1",
            Port = serverA.Port,
            IsEnabled = true,
            DedupWindowSeconds = -1,
            DedupWindowMs = 0
        };

        var deviceB = new DeviceUpsertModel
        {
            DeviceId = "DEV_EXPLICIT_OFF",
            DeviceName = "显式关闭去重",
            NetworkZone = "测试区C-NAT",
            Host = "127.0.0.1",
            Port = serverB.Port,
            IsEnabled = true,
            DedupWindowSeconds = 0,
            DedupWindowMs = 0
        };

        using (var rA = await harness.PostJsonAsync("/api/devices", deviceA, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, rA.StatusCode);
        }

        using (var rB = await harness.PostJsonAsync("/api/devices", deviceB, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, rB.StatusCode);
        }

        await Task.WhenAll(
            serverA.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5)),
            serverB.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5)));

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var sA = await harness.GetJsonAsync("/api/devices/DEV_FOLLOW_GLOBAL", HostJsonContext.Default.DeviceSnapshot);
                var sB = await harness.GetJsonAsync("/api/devices/DEV_EXPLICIT_OFF", HostJsonContext.Default.DeviceSnapshot);
                return sA.State == ReaderConnectionState.Connected && sB.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        await serverA.SendAsciiAsync("OVERRIDE_PANEL\r\n");
        await serverB.SendAsciiAsync("OVERRIDE_PANEL\r\n");
        await Task.Delay(80);
        await serverA.SendAsciiAsync("OVERRIDE_PANEL\r\n");
        await serverB.SendAsciiAsync("OVERRIDE_PANEL\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var sA = await harness.GetJsonAsync("/api/devices/DEV_FOLLOW_GLOBAL", HostJsonContext.Default.DeviceSnapshot);
                var sB = await harness.GetJsonAsync("/api/devices/DEV_EXPLICIT_OFF", HostJsonContext.Default.DeviceSnapshot);
                var recA = await harness.GetAllBarcodesAsync(deviceId: "DEV_FOLLOW_GLOBAL");
                var recB = await harness.GetAllBarcodesAsync(deviceId: "DEV_EXPLICIT_OFF");
                return sA.TodayOkCount == 1 &&
                       sA.TodayDuplicateCount == 1 &&
                       recA.Count == 1 &&
                       sB.TodayOkCount == 2 &&
                       sB.TodayDuplicateCount == 0 &&
                       recB.Count == 2;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Global vs per-device dedup override did not behave as expected.");

        // Extra settle delay to confirm Device A never persists the duplicate.
        await Task.Delay(200);
        Assert.Single(await harness.GetAllBarcodesAsync(deviceId: "DEV_FOLLOW_GLOBAL"));
        Assert.Equal(2, (await harness.GetAllBarcodesAsync(deviceId: "DEV_EXPLICIT_OFF")).Count);
    }

    #endregion

    #region SQL Server Outage Fallback + Idempotent Batch Replay + /api/sqlserver/test-connection

    [Fact]
    public async Task SqlServerOutage_SpoolsToJsonlFallback_AndIdempotentlyReplaysBatchWithTestConnectionEndpoint()
    {
        var spySink = new SpyExternalTraceSink();
        spySink.SetOutage("Simulated SQL Server network outage");

        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.Configure<SqlServerSinkOptions>(options =>
            {
                options.Enabled = true;
                options.TableName = "dbo.PANEL_TRACE";
                options.BulkWriteMode = "SqlBulkCopy";
                options.BatchSize = 50;
                options.BatchFlushIntervalMs = 80;
                options.SkipNoRead = true;
                options.FallbackScanIntervalSeconds = 3600;
            });

            builder.Services.RemoveAll<IExternalTraceSink>();
            builder.Services.AddSingleton<IExternalTraceSink>(spySink);
        });

        await harness.InitializeAuthAsync();

        var device = new DeviceUpsertModel
        {
            DeviceId = "DEV_SQL_OUTAGE",
            DeviceName = "SQLServer断库兜底读码器",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true,
            MainEqpId = "DEMO003",
            MainEqpName = "模拟主设备丙",
            TraceType = "TrackIn"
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
                var snap = await harness.GetJsonAsync("/api/devices/DEV_SQL_OUTAGE", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // 1. Send 8 barcodes while SQL Server sink is throwing & unhealthy.
        var expectedPanels = new HashSet<string>(StringComparer.Ordinal);
        var burst = new StringBuilder();
        for (var i = 1; i <= 8; i++)
        {
            var code = $"SQL_OUTAGE_{i:D2}";
            expectedPanels.Add(code);
            burst.Append(code).Append("\r\n");
        }

        await server.SendAsciiAsync(burst.ToString());

        // 2. Wait for SQLite to persist all 8 records AND SQL Server dispatcher to spool all 8 to fallback_sqlserver/*.jsonl.
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var sqlite = await harness.GetAllBarcodesAsync(deviceId: "DEV_SQL_OUTAGE");
                var pendingFiles = Directory.Exists(harness.SqlServerFallbackDirectory)
                    ? Directory.GetFiles(harness.SqlServerFallbackDirectory, "pending_*.jsonl")
                    : Array.Empty<string>();
                if (sqlite.Count < 8 || pendingFiles.Length == 0)
                {
                    return false;
                }

                var health = await harness.GetJsonAsync(
                    "/api/health",
                    HostJsonContext.Default.SystemHealthSnapshot,
                    harness.AnonymousClient);
                return health.SqlServerPendingFallbackCount == 8;
            },
            TimeSpan.FromSeconds(10),
            failureMessage: "Expected 8 records persisted in SQLite and spooled to fallback_sqlserver/*.jsonl.");

        // 3. Assert SQLite persisted all 8 records cleanly despite SQL Server outage.
        var sqliteRecords = await harness.GetAllBarcodesAsync(deviceId: "DEV_SQL_OUTAGE");
        Assert.Equal(8, sqliteRecords.Count);
        Assert.True(expectedPanels.SetEquals(sqliteRecords.Select(static r => r.Barcode)));

        // 4. Assert fallback_sqlserver/pending_*.jsonl exists on disk.
        var pendingFilesOnDisk = Directory.GetFiles(harness.SqlServerFallbackDirectory, "pending_*.jsonl");
        Assert.NotEmpty(pendingFilesOnDisk);

        // 5. Assert GET /api/health reports Degraded with sqlServerEnabled=true, sqlServerHealthy=false, sqlServerPendingFallbackCount=8.
        var degradedHealth = await harness.GetJsonAsync(
            "/api/health",
            HostJsonContext.Default.SystemHealthSnapshot,
            harness.AnonymousClient);
        Assert.True(degradedHealth.DatabaseHealthy);
        Assert.True(degradedHealth.SqlServerEnabled);
        Assert.False(degradedHealth.SqlServerHealthy);
        Assert.Equal(8, degradedHealth.SqlServerPendingFallbackCount);
        Assert.Equal("Degraded", degradedHealth.Status);

        // 6. Assert POST /api/sqlserver/test-connection returns healthy=false, pendingFallbackCount=8.
        using (var testConnOutageResp = await harness.Client.PostAsync("/api/sqlserver/test-connection", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, testConnOutageResp.StatusCode);
            var outageTest = await TestHostHarness.ReadJsonAsync(
                testConnOutageResp,
                HostJsonContext.Default.SqlServerTestResponse);
            Assert.NotNull(outageTest);
            Assert.True(outageTest.Enabled);
            Assert.False(outageTest.Healthy);
            Assert.Equal(8, outageTest.PendingFallbackCount);
            Assert.Equal("dbo.PANEL_TRACE", outageTest.TableName);
        }

        // 7. Flip spy sink back to healthy and invoke ISqlServerFallbackCompensationService.RunOnceAsync().
        spySink.SetHealthy("连接正常（目标表 [dbo].[PANEL_TRACE]）");
        var sqlCompensation = harness.App.Services.GetRequiredService<ISqlServerFallbackCompensationService>();

        var firstReplayInserted = await sqlCompensation.RunOnceAsync();
        Assert.Equal(8, firstReplayInserted);

        // Second RunOnceAsync is idempotent and inserts 0.
        var secondReplayInserted = await sqlCompensation.RunOnceAsync();
        Assert.Equal(0, secondReplayInserted);

        // 8. Verify all 8 records were replayed in batch with isReplay == true.
        var replayBatches = spySink.GetBatches().Where(static b => b.IsReplay).ToList();
        Assert.NotEmpty(replayBatches);
        Assert.Contains(replayBatches, static b => b.Records.Count == 8);
        Assert.All(replayBatches, static b => Assert.Equal(0, b.DedupWindowSeconds));

        var replayedRecords = replayBatches.SelectMany(static b => b.Records).ToList();
        Assert.Equal(8, replayedRecords.Count);
        Assert.True(expectedPanels.SetEquals(replayedRecords.Select(static r => r.PanelId)));

        // 9. Verify fallback_sqlserver has 0 pending files.
        Assert.Empty(Directory.GetFiles(harness.SqlServerFallbackDirectory, "pending_*.jsonl"));

        // 10. Verify POST /api/sqlserver/test-connection reports healthy=true, pendingFallbackCount=0.
        using (var testConnRecoveredResp = await harness.Client.PostAsync("/api/sqlserver/test-connection", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, testConnRecoveredResp.StatusCode);
            var recoveredTest = await TestHostHarness.ReadJsonAsync(
                testConnRecoveredResp,
                HostJsonContext.Default.SqlServerTestResponse);
            Assert.NotNull(recoveredTest);
            Assert.True(recoveredTest.Enabled);
            Assert.True(recoveredTest.Healthy);
            Assert.Equal(0, recoveredTest.PendingFallbackCount);
        }

        // 11. Verify GET /api/health returns Healthy.
        var healthySnapshot = await harness.GetJsonAsync(
            "/api/health",
            HostJsonContext.Default.SystemHealthSnapshot,
            harness.AnonymousClient);
        Assert.Equal("Healthy", healthySnapshot.Status);
        Assert.True(healthySnapshot.DatabaseHealthy);
        Assert.True(healthySnapshot.SqlServerEnabled);
        Assert.True(healthySnapshot.SqlServerHealthy);
        Assert.Equal(0, healthySnapshot.SqlServerPendingFallbackCount);
    }

    #endregion

    #region SQLite Schema V1/V2 -> V4 Non-Destructive Upgrade

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SqliteSchemaUpgrade_PreservesLegacyDevice_AndPersistsIgnoreNoRead(int oldVersion)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"rc-v{oldVersion}-upgrade-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(tempRoot, "data");
        var dbPath = Path.Combine(dataDir, "collector.db");
        Directory.CreateDirectory(dataDir);

        try
        {
            // 1. Manually create an old V1 SQLite DB WITHOUT the 6 V2 columns on devices.
            var v1ConnString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ConnectionString;

            await using (var conn = new SqliteConnection(v1ConnString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE devices (
                        device_id          TEXT PRIMARY KEY,
                        device_name        TEXT NOT NULL,
                        network_zone       TEXT NOT NULL DEFAULT '默认区域',
                        protocol_key       TEXT NOT NULL DEFAULT 'Generic.TcpClient',
                        host               TEXT NOT NULL,
                        port               INTEGER NOT NULL DEFAULT 4321,
                        local_bind_ip      TEXT NOT NULL DEFAULT '',
                        is_enabled         INTEGER NOT NULL DEFAULT 1,
                        connect_timeout_ms INTEGER NOT NULL DEFAULT 5000,
                        header_prefix      TEXT NOT NULL DEFAULT '',
                        tail_delimiter     TEXT NOT NULL DEFAULT '\r\n',
                        encoding_name      TEXT NOT NULL DEFAULT 'ASCII',
                        no_read_tokens     TEXT NOT NULL DEFAULT 'NoRead',
                        frame_timeout_ms   INTEGER NOT NULL DEFAULT 50,
                        dedup_window_ms    INTEGER NOT NULL DEFAULT 0,
                        keepalive_time_ms  INTEGER NOT NULL DEFAULT 15000,
                        keepalive_intv_ms  INTEGER NOT NULL DEFAULT 5000,
                        max_reconnect_ms   INTEGER NOT NULL DEFAULT 10000,
                        remark             TEXT NOT NULL DEFAULT '',
                        created_at         TEXT NOT NULL,
                        updated_at         TEXT NOT NULL
                    );

                    CREATE TABLE system_settings (
                        setting_key        TEXT PRIMARY KEY,
                        setting_value      TEXT NOT NULL,
                        updated_at         TEXT NOT NULL
                    );

                    INSERT INTO system_settings (setting_key, setting_value, updated_at)
                    VALUES ('schema_version', '1', '2026-01-01T00:00:00.0000000+00:00');

                    INSERT INTO devices (
                        device_id, device_name, network_zone, protocol_key, host, port,
                        local_bind_ip, is_enabled, connect_timeout_ms, header_prefix, tail_delimiter,
                        encoding_name, no_read_tokens, frame_timeout_ms, dedup_window_ms,
                        keepalive_time_ms, keepalive_intv_ms, max_reconnect_ms, remark, created_at, updated_at
                    ) VALUES (
                        'LEGACY_DEV_01', '旧版测试区A读码器', '测试区A-192.0.2.x', 'Generic.TcpClient', '192.0.2.25', 4321,
                        '', 1, 5000, '', '\r\n',
                        'ASCII', 'NoRead', 50, 0,
                        15000, 5000, 10000, 'V1 legacy row',
                        '2026-01-01T00:00:00.0000000+00:00', '2026-01-01T00:00:00.0000000+00:00'
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();
                if (oldVersion == 2)
                {
                    cmd.CommandText = """
                        ALTER TABLE devices ADD COLUMN main_eqp_id TEXT NOT NULL DEFAULT '';
                        ALTER TABLE devices ADD COLUMN main_eqp_name TEXT NOT NULL DEFAULT '';
                        ALTER TABLE devices ADD COLUMN default_lot_id TEXT NOT NULL DEFAULT '';
                        ALTER TABLE devices ADD COLUMN slice_type TEXT NOT NULL DEFAULT '';
                        ALTER TABLE devices ADD COLUMN trace_type TEXT NOT NULL DEFAULT 'TrackIn';
                        ALTER TABLE devices ADD COLUMN dedup_window_seconds INTEGER NOT NULL DEFAULT -1;
                        UPDATE devices SET main_eqp_id = 'LEGACY_MAIN', dedup_window_seconds = 7;
                        UPDATE system_settings SET setting_value = '2' WHERE setting_key = 'schema_version';
                        """;
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            // 2. Upgrade the isolated legacy database.
            var options = Options.Create(new CollectorOptions
            {
                BaseDirectory = tempRoot,
                DataDirectory = dataDir,
                DatabasePath = dbPath
            });
            var connectionFactory = new SqliteConnectionFactory(options);
            var initializer = new SqliteDatabaseInitializer(connectionFactory, NullLogger<SqliteDatabaseInitializer>.Instance);
            var deviceRepo = new SqliteDeviceRepository(connectionFactory);
            var settingRepo = new SqliteSystemSettingRepository(connectionFactory);

            await initializer.InitializeAsync();

            // 3. Existing devices must still collect NoRead after upgrading.
            var schemaVersion = await settingRepo.GetAsync("schema_version");
            Assert.Equal("4", schemaVersion);
            Assert.Equal(default, (await deviceRepo.GetConnectionTimesAsync())["LEGACY_DEV_01"]);

            var legacy = await deviceRepo.GetByIdAsync("LEGACY_DEV_01");
            Assert.NotNull(legacy);
            Assert.Equal("旧版测试区A读码器", legacy.DeviceName);
            Assert.Equal("测试区A-192.0.2.x", legacy.NetworkZone);
            Assert.Equal("192.0.2.25", legacy.Host);
            Assert.Equal(4321, legacy.Port);
            Assert.Equal("V1 legacy row", legacy.Remark);

            Assert.Equal("NoRead", legacy.NoReadTokens);
            Assert.False(legacy.IgnoreNoRead);
            Assert.Equal("TrackIn", legacy.TraceType);
            Assert.Equal(oldVersion == 1 ? -1 : 7, legacy.DedupWindowSeconds);
            Assert.Equal(oldVersion == 1 ? string.Empty : "LEGACY_MAIN", legacy.MainEqpId);
            Assert.Equal(string.Empty, legacy.MainEqpName);
            Assert.Equal(string.Empty, legacy.DefaultLotId);
            Assert.Equal(string.Empty, legacy.SliceType);

            // 4. Update the migrated row and verify all device options survive.
            var upgraded = legacy with
            {
                MainEqpId = "DEMO001",
                MainEqpName = "模拟主设备甲",
                DefaultLotId = "DEMOLOT0001",
                SliceType = "SLICE_X",
                TraceType = "TrackOut",
                DedupWindowSeconds = 45,
                IgnoreNoRead = true,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await deviceRepo.UpdateAsync(upgraded);

            var reloaded = await deviceRepo.GetByIdAsync("LEGACY_DEV_01");
            Assert.NotNull(reloaded);
            Assert.Equal("DEMO001", reloaded.MainEqpId);
            Assert.Equal("模拟主设备甲", reloaded.MainEqpName);
            Assert.Equal("DEMOLOT0001", reloaded.DefaultLotId);
            Assert.Equal("SLICE_X", reloaded.SliceType);
            Assert.Equal("TrackOut", reloaded.TraceType);
            Assert.Equal(45, reloaded.DedupWindowSeconds);
            Assert.True(reloaded.IgnoreNoRead);

            // 5. Re-running migrations must leave an explicit opt-in intact.
            await initializer.InitializeAsync();
            Assert.Equal("4", await settingRepo.GetAsync("schema_version"));
            Assert.Equal(reloaded, Assert.Single(await deviceRepo.GetAllAsync()));

            // 6. Exercise inserts and both branches of the bulk import.
            await deviceRepo.InsertAsync(upgraded with { DeviceId = "INSERT_DEV" });
            Assert.True((await deviceRepo.GetByIdAsync("INSERT_DEV"))?.IgnoreNoRead);
            await deviceRepo.UpsertManyAsync([
                upgraded with { DeviceId = "INSERT_DEV", IgnoreNoRead = false },
                upgraded with { DeviceId = "IMPORT_DEV", IgnoreNoRead = true }
            ]);
            Assert.False((await deviceRepo.GetByIdAsync("INSERT_DEV"))?.IgnoreNoRead);
            Assert.True((await deviceRepo.GetByIdAsync("IMPORT_DEV"))?.IgnoreNoRead);
        }
        finally
        {
            TestHostHarness.ClearReadOnlyAttributes(tempRoot);
            if (Directory.Exists(tempRoot))
            {
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        Directory.Delete(tempRoot, recursive: true);
                        break;
                    }
                    catch (IOException)
                    {
                        await Task.Delay(50);
                    }
                }
            }
        }
    }

    #endregion

    private sealed record RecordedBatch(
        IReadOnlyList<PanelTraceRecord> Records,
        int DedupWindowSeconds,
        bool IsReplay);

    private sealed class SpyExternalTraceSink : IExternalTraceSink
    {
        private readonly Lock _stateLock = new();
        private readonly ConcurrentQueue<RecordedBatch> _batches = new();
        private readonly ConcurrentDictionary<string, byte> _seenIds = new(StringComparer.OrdinalIgnoreCase);

        private bool _healthy = true;
        private string _healthMessage = "连接正常";
        private int _totalRecordsReceived;

        public bool IsEnabled => true;

        public int TotalRecordsReceived => Volatile.Read(ref _totalRecordsReceived);

        public void SetOutage(string message)
        {
            lock (_stateLock)
            {
                _healthy = false;
                _healthMessage = message;
            }
        }

        public void SetHealthy(string message = "连接正常")
        {
            lock (_stateLock)
            {
                _healthy = true;
                _healthMessage = message;
            }
        }

        public List<RecordedBatch> GetBatches() => _batches.ToList();

        public List<PanelTraceRecord> GetAllRecords() =>
            _batches.SelectMany(static b => b.Records).ToList();

        public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExternalSinkBatchResult> InsertBatchAsync(
            IReadOnlyList<PanelTraceRecord> batch,
            int dedupWindowSeconds,
            bool isReplay = false,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(batch);

            bool healthy;
            string message;
            lock (_stateLock)
            {
                healthy = _healthy;
                message = _healthMessage;
            }

            if (!healthy)
            {
                throw new InvalidOperationException(message);
            }

            var snapshot = batch.ToArray();
            var inserted = 0;
            foreach (var rec in snapshot)
            {
                if (_seenIds.TryAdd(rec.Id, 0))
                {
                    inserted++;
                }
            }

            _batches.Enqueue(new RecordedBatch(snapshot, dedupWindowSeconds, isReplay));
            Interlocked.Add(ref _totalRecordsReceived, snapshot.Length);

            return Task.FromResult(new ExternalSinkBatchResult(
                AttemptedCount: snapshot.Length,
                InsertedCount: inserted,
                DeduplicatedCount: snapshot.Length - inserted));
        }

        public Task<(bool Healthy, string Message)> CheckHealthAsync(CancellationToken ct = default)
        {
            lock (_stateLock)
            {
                return Task.FromResult((_healthy, _healthMessage));
            }
        }
    }
}

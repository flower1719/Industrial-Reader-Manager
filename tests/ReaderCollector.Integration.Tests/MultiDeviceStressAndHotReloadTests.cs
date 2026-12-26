using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ReaderCollector.Application.Models;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class MultiDeviceStressAndHotReloadTests
{
    [Fact]
    public async Task FiftyVirtualTcpReaders_WithFaultInjectionAndRecovery_ZeroLostBarcodes()
    {
        const int totalDevices = 50;
        string[] zones = ["测试区A-192.0.2.x", "测试区B-198.51.100.x", "测试区C-NAT"];
        int[] faultIndices = [0, 10, 20, 30, 40];
        var faultIndexSet = faultIndices.ToHashSet();

        var servers = new VirtualTcpReaderServer[totalDevices];
        var deviceIds = new string[totalDevices];
        var deviceZones = new string[totalDevices];

        try
        {
            // 1. Spin up 50 real loopback TCP virtual reader servers across 3 network zones.
            for (var i = 0; i < totalDevices; i++)
            {
                servers[i] = await VirtualTcpReaderServer.StartNewAsync();
                deviceIds[i] = $"DH_{i + 1:D2}";
                deviceZones[i] = zones[i % zones.Length];
            }

            await using var harness = await TestHostHarness.StartAsync();
            await harness.InitializeAuthAsync();

            // 2. Bulk-import all 50 devices via POST /api/devices/import.
            var importModels = new List<DeviceUpsertModel>(totalDevices);
            for (var i = 0; i < totalDevices; i++)
            {
                importModels.Add(new DeviceUpsertModel
                {
                    DeviceId = deviceIds[i],
                    DeviceName = $"工业读码器-{i + 1:D2}",
                    NetworkZone = deviceZones[i],
                    ProtocolKey = ProtocolKeys.GenericTcpClient,
                    Host = "127.0.0.1",
                    Port = servers[i].Port,
                    IsEnabled = true,
                    TailDelimiter = "\\r\\n",
                    NoReadTokens = "NoRead",
                    DedupWindowMs = 0,
                    ConnectTimeoutMs = 3000,
                    MaxReconnectDelayMs = 1500
                });
            }

            using (var importResp = await harness.PostJsonAsync(
                "/api/devices/import",
                new ImportDevicesRequest(importModels, OverwriteExisting: false),
                HostJsonContext.Default.ImportDevicesRequest))
            {
                Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
                var importResult = await TestHostHarness.ReadJsonAsync(importResp, HostJsonContext.Default.DeviceImportResult);
                Assert.NotNull(importResult);
                Assert.Equal(50, importResult.Imported);
                Assert.Equal(0, importResult.Failed);
                Assert.Empty(importResult.Errors);
            }

            // 3. Wait until all 50 devices reach state == Connected and all servers accepted connections.
            await Task.WhenAll(servers.Select(s => s.WaitForClientConnectedAsync(TimeSpan.FromSeconds(15), minTotalAccepted: 1)));

            await TestHostHarness.WaitUntilAsync(
                async () =>
                {
                    var snapshots = await harness.GetJsonAsync(
                        "/api/devices",
                        HostJsonContext.Default.ListDeviceSnapshot);
                    return snapshots.Count == totalDevices &&
                           snapshots.All(static s => s.State == ReaderConnectionState.Connected);
                },
                TimeSpan.FromSeconds(15),
                failureMessage: "Not all 50 virtual readers reached Connected state.");

            // Track every single expected OK barcode (DeviceId -> HashSet<string>) and expected NoRead count.
            var expectedOkBarcodes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < totalDevices; i++)
            {
                expectedOkBarcodes[deviceIds[i]] = new HashSet<string>(StringComparer.Ordinal);
            }

            // 4. Phase 1: All 50 readers send sticky packets, fragmented packets, and NoRead concurrently.
            //    Per device: 2 sticky OK + 1 fragmented OK + 1 NoRead = 4 records => 200 total.
            var phase1Tasks = new Task[totalDevices];
            for (var i = 0; i < totalDevices; i++)
            {
                var idx = i;
                var devId = deviceIds[idx];
                var b1 = $"{devId}_STICKY_1";
                var b2 = $"{devId}_STICKY_2";
                var b3 = $"{devId}_FRAG_3";
                expectedOkBarcodes[devId].Add(b1);
                expectedOkBarcodes[devId].Add(b2);
                expectedOkBarcodes[devId].Add(b3);

                phase1Tasks[idx] = Task.Run(async () =>
                {
                    // Sticky packet: two frames in one TCP write.
                    await servers[idx].SendAsciiAsync($"{b1}\r\n{b2}\r\n");

                    // Fragmented packet: single frame split across two TCP writes.
                    var fullFrag = $"{b3}\r\n";
                    var splitAt = fullFrag.Length / 2;
                    await servers[idx].SendAsciiAsync(fullFrag[..splitAt]);
                    await Task.Delay(25);
                    await servers[idx].SendAsciiAsync(fullFrag[splitAt..]);

                    // NoRead frame.
                    await servers[idx].SendAsciiAsync("NoRead\r\n");
                });
            }

            await Task.WhenAll(phase1Tasks);

            const int phase1ExpectedCount = totalDevices * 4; // 200
            await TestHostHarness.WaitUntilAsync(
                async () =>
                {
                    var paged = await harness.GetJsonAsync(
                        "/api/logs/barcodes?page=1&pageSize=1",
                        HostJsonContext.Default.PagedResultBarcodeRecord);
                    return paged.TotalCount >= phase1ExpectedCount;
                },
                TimeSpan.FromSeconds(15),
                failureMessage: $"Phase 1 did not persist all {phase1ExpectedCount} records.");

            // 5. Phase 2 (Fault Injection): Forcibly stop and close 5 virtual readers while the other 45
            //    continue sending barcodes continuously without any disruption.
            await Task.WhenAll(faultIndices.Select(idx => servers[idx].StopAndDropClientsAsync()));

            await TestHostHarness.WaitUntilAsync(
                async () =>
                {
                    var snapshots = await harness.GetJsonAsync(
                        "/api/devices",
                        HostJsonContext.Default.ListDeviceSnapshot);
                    var byId = snapshots.ToDictionary(static s => s.DeviceId, StringComparer.OrdinalIgnoreCase);
                    return faultIndices.All(idx => byId[deviceIds[idx]].State != ReaderConnectionState.Connected);
                },
                TimeSpan.FromSeconds(10),
                failureMessage: "Stopped 5 virtual readers did not transition out of Connected state.");

            // While the 5 faulted readers are offline, the 45 healthy readers continuously send 3 bursts (6 barcodes each = 270).
            var healthySendTasks = new List<Task>(totalDevices - faultIndices.Length);
            for (var i = 0; i < totalDevices; i++)
            {
                if (faultIndexSet.Contains(i))
                {
                    continue;
                }

                var idx = i;
                var devId = deviceIds[idx];
                for (var burst = 1; burst <= 3; burst++)
                {
                    expectedOkBarcodes[devId].Add($"{devId}_MID_{burst}A");
                    expectedOkBarcodes[devId].Add($"{devId}_MID_{burst}B");
                }

                healthySendTasks.Add(Task.Run(async () =>
                {
                    for (var burst = 1; burst <= 3; burst++)
                    {
                        await servers[idx].SendAsciiAsync($"{devId}_MID_{burst}A\r\n{devId}_MID_{burst}B\r\n");
                        await Task.Delay(40);
                    }
                }));
            }

            await Task.WhenAll(healthySendTasks);

            // Assert ZERO impact on the 45 healthy readers while the 5 were down.
            var midSnapshots = await harness.GetJsonAsync("/api/devices", HostJsonContext.Default.ListDeviceSnapshot);
            var midById = midSnapshots.ToDictionary(static s => s.DeviceId, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < totalDevices; i++)
            {
                if (faultIndexSet.Contains(i))
                {
                    continue;
                }

                Assert.Equal(ReaderConnectionState.Connected, midById[deviceIds[i]].State);
                Assert.Equal(0, servers[i].ClientDisconnectCount);
                Assert.Equal(1, servers[i].TotalAcceptedConnections);
            }

            // 6. Phase 3 (Recovery): Restart the 5 faulted listeners on their exact same ports and verify
            //    all 5 auto-reconnect within 15s and deliver post-recovery barcodes.
            var recoveryStopwatch = Stopwatch.StartNew();
            await Task.WhenAll(faultIndices.Select(idx => servers[idx].RestartAsync()));

            await Task.WhenAll(faultIndices.Select(idx =>
                servers[idx].WaitForClientConnectedAsync(TimeSpan.FromSeconds(15), minTotalAccepted: 2)));

            await TestHostHarness.WaitUntilAsync(
                async () =>
                {
                    var snapshots = await harness.GetJsonAsync(
                        "/api/devices",
                        HostJsonContext.Default.ListDeviceSnapshot);
                    var byId = snapshots.ToDictionary(static s => s.DeviceId, StringComparer.OrdinalIgnoreCase);
                    return faultIndices.All(idx => byId[deviceIds[idx]].State == ReaderConnectionState.Connected);
                },
                TimeSpan.FromSeconds(15),
                failureMessage: "All 5 restarted readers did not auto-reconnect within 15s.");

            recoveryStopwatch.Stop();
            Assert.True(
                recoveryStopwatch.Elapsed <= TimeSpan.FromSeconds(15),
                $"Auto-reconnect took {recoveryStopwatch.Elapsed.TotalSeconds:F2}s, exceeding 15s limit.");

            // Send 3 post-recovery barcodes from each of the 5 recovered readers (15 records).
            var postRecoveryTasks = new List<Task>(faultIndices.Length);
            foreach (var idx in faultIndices)
            {
                var devId = deviceIds[idx];
                expectedOkBarcodes[devId].Add($"{devId}_REC_1");
                expectedOkBarcodes[devId].Add($"{devId}_REC_2");
                expectedOkBarcodes[devId].Add($"{devId}_REC_3");

                var capturedIdx = idx;
                postRecoveryTasks.Add(Task.Run(async () =>
                {
                    await servers[capturedIdx].SendAsciiAsync($"{devId}_REC_1\r\n{devId}_REC_2\r\n");
                    await Task.Delay(20);
                    await servers[capturedIdx].SendAsciiAsync($"{devId}_REC_3\r\n");
                }));
            }

            await Task.WhenAll(postRecoveryTasks);

            // 7. Verify ZERO lost barcodes across all 50 readers!
            const int expectedTotalRecords = (50 * 4) + (45 * 6) + (5 * 3); // 200 + 270 + 15 = 485
            await TestHostHarness.WaitUntilAsync(
                async () =>
                {
                    var paged = await harness.GetJsonAsync(
                        "/api/logs/barcodes?page=1&pageSize=1",
                        HostJsonContext.Default.PagedResultBarcodeRecord);
                    return paged.TotalCount >= expectedTotalRecords;
                },
                TimeSpan.FromSeconds(15),
                failureMessage: $"Expected {expectedTotalRecords} total barcodes persisted across 50 readers.");

            var allRecords = await harness.GetAllBarcodesAsync();
            Assert.Equal(expectedTotalRecords, allRecords.Count);

            var groupedByDevice = allRecords
                .GroupBy(static r => r.DeviceId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            Assert.Equal(totalDevices, groupedByDevice.Count);

            for (var i = 0; i < totalDevices; i++)
            {
                var devId = deviceIds[i];
                var expectedZone = deviceZones[i];
                var records = groupedByDevice[devId];

                var okRecords = records.Where(static r => !r.IsNoRead).ToList();
                var noReadRecords = records.Where(static r => r.IsNoRead).ToList();

                Assert.Single(noReadRecords);
                Assert.Equal("NoRead", noReadRecords[0].Barcode);
                Assert.Equal(expectedZone, noReadRecords[0].NetworkZone);

                var actualOkSet = okRecords.Select(static r => r.Barcode).ToHashSet(StringComparer.Ordinal);
                Assert.Equal(expectedOkBarcodes[devId].Count, okRecords.Count);
                Assert.True(
                    expectedOkBarcodes[devId].SetEquals(actualOkSet),
                    $"Barcode mismatch for {devId}: expected {expectedOkBarcodes[devId].Count}, actual {actualOkSet.Count}.");
                Assert.All(okRecords, r => Assert.Equal(expectedZone, r.NetworkZone));

                if (!faultIndexSet.Contains(i))
                {
                    Assert.Equal(0, servers[i].ClientDisconnectCount);
                }
            }
        }
        finally
        {
            var disposeTasks = servers
                .Where(static s => s is not null)
                .Select(static s => s.DisposeAsync().AsTask());
            await Task.WhenAll(disposeTasks);
        }
    }

    [Fact]
    public async Task SingleDeviceHotReload_UpdatesTargetWithoutDisconnectingOtherDevice()
    {
        await using var serverA = await VirtualTcpReaderServer.StartNewAsync();
        await using var serverB = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        var devA = new DeviceUpsertModel
        {
            DeviceId = "DEV_A",
            DeviceName = "热重载目标设备A",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = serverA.Port,
            IsEnabled = true
        };

        var devB = new DeviceUpsertModel
        {
            DeviceId = "DEV_B",
            DeviceName = "受保护隔离设备B",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = serverB.Port,
            IsEnabled = true
        };

        using (var respA = await harness.PostJsonAsync("/api/devices", devA, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, respA.StatusCode);
        }

        using (var respB = await harness.PostJsonAsync("/api/devices", devB, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, respB.StatusCode);
        }

        await serverA.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5), minTotalAccepted: 1);
        await serverB.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5), minTotalAccepted: 1);

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snapA = await harness.GetJsonAsync("/api/devices/DEV_A", HostJsonContext.Default.DeviceSnapshot);
                var snapB = await harness.GetJsonAsync("/api/devices/DEV_B", HostJsonContext.Default.DeviceSnapshot);
                return snapA.State == ReaderConnectionState.Connected && snapB.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "DEV_A and DEV_B did not both reach Connected.");

        var originalSocketB = serverB.LatestClientSocket;
        Assert.NotNull(originalSocketB);

        await serverB.SendAsciiAsync("DEV_B_BEFORE_RELOAD\r\n");

        // Hot-reload DEV_A via PUT /api/devices/DEV_A.
        var updatedDevA = devA with
        {
            DeviceName = "热重载后设备A-V2",
            Remark = "hot-reloaded-online"
        };

        using (var updateResp = await harness.PutJsonAsync(
            "/api/devices/DEV_A",
            updatedDevA,
            HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
            var updatedSnapshot = await TestHostHarness.ReadJsonAsync(updateResp, HostJsonContext.Default.DeviceSnapshot);
            Assert.NotNull(updatedSnapshot);
            Assert.Equal("热重载后设备A-V2", updatedSnapshot.DeviceName);
            Assert.Equal("hot-reloaded-online", updatedSnapshot.Remark);
        }

        // DEV_A must cleanly reconnect (new TCP connection accepted).
        await serverA.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5), minTotalAccepted: 2);
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snapA = await harness.GetJsonAsync("/api/devices/DEV_A", HostJsonContext.Default.DeviceSnapshot);
                return snapA.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "DEV_A did not reconnect after hot reload.");

        // Send barcodes on both devices after hot reload.
        await serverA.SendAsciiAsync("DEV_A_AFTER_RELOAD\r\n");
        await serverB.SendAsciiAsync("DEV_B_AFTER_RELOAD\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var all = await harness.GetAllBarcodesAsync();
                return all.Count >= 3;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected 3 barcodes across DEV_A and DEV_B.");

        // Prove DEV_B's underlying TCP socket was NEVER disconnected!
        Assert.Equal(1, serverB.TotalAcceptedConnections);
        Assert.Equal(0, serverB.ClientDisconnectCount);
        Assert.Same(originalSocketB, serverB.LatestClientSocket);

        var finalSnapB = await harness.GetJsonAsync("/api/devices/DEV_B", HostJsonContext.Default.DeviceSnapshot);
        Assert.Equal(ReaderConnectionState.Connected, finalSnapB.State);
        Assert.Equal(2, finalSnapB.TodayOkCount);

        var finalSnapA = await harness.GetJsonAsync("/api/devices/DEV_A", HostJsonContext.Default.DeviceSnapshot);
        Assert.Equal(ReaderConnectionState.Connected, finalSnapA.State);
        Assert.Equal("热重载后设备A-V2", finalSnapA.DeviceName);
        Assert.Equal(1, finalSnapA.TodayOkCount);
    }

    [Fact]
    public async Task Deduplication_SuppressesRepeatedValidBarcodeWithinWindow_AndNeverDeduplicatesNoRead()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        var device = new DeviceUpsertModel
        {
            DeviceId = "DEV_DEDUP",
            DeviceName = "防抖去重测试读码器",
            NetworkZone = "测试区B-198.51.100.x",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true,
            DedupWindowMs = 2000,
            NoReadTokens = "NoRead"
        };

        using (var resp = await harness.PostJsonAsync("/api/devices", device, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        await server.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5));
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_DEDUP", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        // Send duplicate valid barcode 50ms apart (within 2000ms DedupWindowMs).
        await server.SendAsciiAsync("DUP_CODE\r\n");
        await Task.Delay(50);
        await server.SendAsciiAsync("DUP_CODE\r\n");

        // Send two NoRead frames 50ms apart: NoRead must NEVER be deduplicated.
        await Task.Delay(50);
        await server.SendAsciiAsync("NoRead\r\n");
        await Task.Delay(50);
        await server.SendAsciiAsync("NoRead\r\n");

        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_DEDUP", HostJsonContext.Default.DeviceSnapshot);
                var paged = await harness.GetJsonAsync(
                    "/api/logs/barcodes?deviceId=DEV_DEDUP&page=1&pageSize=20",
                    HostJsonContext.Default.PagedResultBarcodeRecord);
                return snap.TodayOkCount == 1 &&
                       snap.TodayDuplicateCount == 1 &&
                       snap.TodayNoReadCount == 2 &&
                       paged.TotalCount == 3;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Deduplication stats/records did not converge.");

        // Wait an extra flush window to make sure no unexpected 4th record appears.
        await Task.Delay(250);

        var finalSnap = await harness.GetJsonAsync("/api/devices/DEV_DEDUP", HostJsonContext.Default.DeviceSnapshot);
        Assert.Equal(1, finalSnap.TodayOkCount);
        Assert.Equal(1, finalSnap.TodayDuplicateCount);
        Assert.Equal(2, finalSnap.TodayNoReadCount);

        var barcodes = await harness.GetAllBarcodesAsync(deviceId: "DEV_DEDUP");
        Assert.Equal(3, barcodes.Count);
        Assert.Single(barcodes, static r => !r.IsNoRead && r.Barcode == "DUP_CODE");
        Assert.Equal(2, barcodes.Count(static r => r.IsNoRead && r.Barcode == "NoRead"));
    }

    [Fact]
    public async Task SseLogStream_DeliversEventLogJsonWithBarcodeAndNonEmptyRawHex()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        var device = new DeviceUpsertModel
        {
            DeviceId = "DEV_SSE",
            DeviceName = "SSE实时推送测试读码器",
            NetworkZone = "测试区C-NAT",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = true
        };

        using (var resp = await harness.PostJsonAsync("/api/devices", device, HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        await server.WaitForClientConnectedAsync(TimeSpan.FromSeconds(5));
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var snap = await harness.GetJsonAsync("/api/devices/DEV_SSE", HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5));

        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sseClient = harness.CreateExtraClient(shareCookies: true, timeout: Timeout.InfiniteTimeSpan);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/logs/stream?deviceId=DEV_SSE");
        using var response = await sseClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync(sseCts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        // Read initial ": connected" comment line so the SSE stream is established.
        var initialLine = await reader.ReadLineAsync(sseCts.Token);
        Assert.NotNull(initialLine);
        Assert.StartsWith(": connected", initialLine, StringComparison.Ordinal);

        // Allow server enumerator to register in RealtimeLogBroadcaster before emitting barcode.
        await Task.Delay(150, sseCts.Token);

        const string expectedBarcode = "SSE_LIVE_CODE_2026";
        await server.SendAsciiAsync($"{expectedBarcode}\r\n", sseCts.Token);

        string? currentEventName = null;
        RealtimeLogEvent? matchedEvent = null;

        while (!sseCts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(sseCts.Token);
            if (line is null)
            {
                break;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEventName = line["event:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal) &&
                string.Equals(currentEventName, "log", StringComparison.Ordinal))
            {
                var json = line["data:".Length..].Trim();
                var evt = JsonSerializer.Deserialize(json, HostJsonContext.Default.RealtimeLogEvent);
                if (evt is not null &&
                    string.Equals(evt.Kind, RealtimeLogKinds.Barcode, StringComparison.Ordinal) &&
                    string.Equals(evt.Barcode, expectedBarcode, StringComparison.Ordinal))
                {
                    matchedEvent = evt;
                    break;
                }
            }
        }

        Assert.NotNull(matchedEvent);
        Assert.Equal("DEV_SSE", matchedEvent.DeviceId);
        Assert.Equal("测试区C-NAT", matchedEvent.NetworkZone);
        Assert.Equal(expectedBarcode, matchedEvent.Barcode);
        Assert.False(matchedEvent.IsNoRead);
        Assert.False(string.IsNullOrWhiteSpace(matchedEvent.RawHex));

        var expectedHexPrefix = Convert.ToHexString(Encoding.ASCII.GetBytes(expectedBarcode));
        Assert.Contains(expectedHexPrefix, matchedEvent.RawHex, StringComparison.OrdinalIgnoreCase);
    }
}

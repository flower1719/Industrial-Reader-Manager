using System.Net;
using System.Net.Sockets;
using ReaderCollector.Application.Models;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class CrossSubnetProbeAndNetworkTests
{
    [Fact]
    public async Task NetworkInterfacesEndpoint_ReturnsAtLeastOneIpv4Interface()
    {
        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        var interfaces = await harness.GetJsonAsync(
            "/api/network/interfaces",
            HostJsonContext.Default.ListNetworkInterfaceInfo);

        Assert.NotEmpty(interfaces);
        Assert.Contains(
            interfaces,
            static nic => IPAddress.TryParse(nic.IpAddress, out var ip) &&
                          ip.AddressFamily == AddressFamily.InterNetwork);
    }

    [Fact]
    public async Task ProbeSingleDevice_AccuratelyClassifiesSuccess_ConnectionRefused_AndLocalBindFailed()
    {
        await using var onlineServer = await VirtualTcpReaderServer.StartNewAsync();
        var closedPort = GetGuaranteedClosedLoopbackPort();

        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        // Create 3 probe target devices (disabled so only ephemeral ProbeAsync sockets are tested).
        var onlineDevice = new DeviceUpsertModel
        {
            DeviceId = "PROBE_OK",
            DeviceName = "在线探针设备",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = onlineServer.Port,
            LocalBindIp = "127.0.0.1",
            IsEnabled = false,
            ConnectTimeoutMs = 3000
        };

        var refusedDevice = new DeviceUpsertModel
        {
            DeviceId = "PROBE_REFUSED",
            DeviceName = "未监听端口设备",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = closedPort,
            IsEnabled = false,
            ConnectTimeoutMs = 3000
        };

        var badBindDevice = new DeviceUpsertModel
        {
            DeviceId = "PROBE_BAD_BIND",
            DeviceName = "非法本地出口网卡设备",
            NetworkZone = "测试区A-192.0.2.x",
            Host = "127.0.0.1",
            Port = onlineServer.Port,
            LocalBindIp = "203.0.113.99",
            IsEnabled = false,
            ConnectTimeoutMs = 3000
        };

        foreach (var model in new[] { onlineDevice, refusedDevice, badBindDevice })
        {
            using var resp = await harness.PostJsonAsync(
                "/api/devices",
                model,
                HostJsonContext.Default.DeviceUpsertModel);
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        // 1. Online loopback listener -> Success, latencyMs >= 0.
        using (var okResp = await harness.Client.PostAsync("/api/devices/PROBE_OK/probe", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            var okResult = await TestHostHarness.ReadJsonAsync(okResp, HostJsonContext.Default.ReaderProbeResult);
            Assert.NotNull(okResult);
            Assert.Equal(ReaderProbeStatus.Success, okResult.Status);
            Assert.True(okResult.LatencyMs >= 0);
            Assert.False(string.IsNullOrWhiteSpace(okResult.DiagnosticMessage));
        }

        // 2. Closed port -> ConnectionRefused with non-empty Chinese diagnosticMessage.
        using (var refusedResp = await harness.Client.PostAsync("/api/devices/PROBE_REFUSED/probe", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, refusedResp.StatusCode);
            var refusedResult = await TestHostHarness.ReadJsonAsync(refusedResp, HostJsonContext.Default.ReaderProbeResult);
            Assert.NotNull(refusedResult);
            Assert.Equal(ReaderProbeStatus.ConnectionRefused, refusedResult.Status);
            Assert.False(string.IsNullOrWhiteSpace(refusedResult.DiagnosticMessage));
            Assert.True(
                ContainsCjkCharacters(refusedResult.DiagnosticMessage),
                $"Expected Chinese diagnostic message, got: '{refusedResult.DiagnosticMessage}'.");
        }

        // 3. Invalid LocalBindIp (203.0.113.99) -> LocalBindFailed with Chinese diagnosticMessage.
        using (var badBindResp = await harness.Client.PostAsync("/api/devices/PROBE_BAD_BIND/probe", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, badBindResp.StatusCode);
            var badBindResult = await TestHostHarness.ReadJsonAsync(badBindResp, HostJsonContext.Default.ReaderProbeResult);
            Assert.NotNull(badBindResult);
            Assert.Equal(ReaderProbeStatus.LocalBindFailed, badBindResult.Status);
            Assert.False(string.IsNullOrWhiteSpace(badBindResult.DiagnosticMessage));
            Assert.True(
                ContainsCjkCharacters(badBindResult.DiagnosticMessage),
                $"Expected Chinese diagnostic message, got: '{badBindResult.DiagnosticMessage}'.");
        }
    }

    [Fact]
    public async Task ProbeBatch_FilteredByNetworkZone_ReturnsOnlyZoneDevicesWithAccurateStatuses()
    {
        await using var onlineServerZoneA = await VirtualTcpReaderServer.StartNewAsync();
        await using var onlineServerZoneB = await VirtualTcpReaderServer.StartNewAsync();
        var closedPort = GetGuaranteedClosedLoopbackPort();

        await using var harness = await TestHostHarness.StartAsync();
        await harness.InitializeAuthAsync();

        const string zoneA = "测试区A-192.0.2.x";
        const string zoneB = "测试区B-198.51.100.x";

        var devices = new List<DeviceUpsertModel>
        {
            new()
            {
                DeviceId = "ZONE_A_OK",
                DeviceName = "测试区A在线设备",
                NetworkZone = zoneA,
                Host = "127.0.0.1",
                Port = onlineServerZoneA.Port,
                IsEnabled = false
            },
            new()
            {
                DeviceId = "ZONE_A_REFUSED",
                DeviceName = "测试区A未监听设备",
                NetworkZone = zoneA,
                Host = "127.0.0.1",
                Port = closedPort,
                IsEnabled = false
            },
            new()
            {
                DeviceId = "ZONE_A_BADBIND",
                DeviceName = "测试区A坏网卡设备",
                NetworkZone = zoneA,
                Host = "127.0.0.1",
                Port = onlineServerZoneA.Port,
                LocalBindIp = "203.0.113.99",
                IsEnabled = false
            },
            new()
            {
                DeviceId = "ZONE_B_OK",
                DeviceName = "测试区B在线设备",
                NetworkZone = zoneB,
                Host = "127.0.0.1",
                Port = onlineServerZoneB.Port,
                IsEnabled = false
            }
        };

        using (var importResp = await harness.PostJsonAsync(
            "/api/devices/import",
            new ImportDevicesRequest(devices, OverwriteExisting: false),
            HostJsonContext.Default.ImportDevicesRequest))
        {
            Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
            var importResult = await TestHostHarness.ReadJsonAsync(importResp, HostJsonContext.Default.DeviceImportResult);
            Assert.NotNull(importResult);
            Assert.Equal(4, importResult.Imported);
            Assert.Equal(0, importResult.Failed);
        }

        using var batchResp = await harness.PostJsonAsync(
            "/api/devices/probe-batch",
            new BatchProbeRequest(NetworkZone: zoneA),
            HostJsonContext.Default.BatchProbeRequest);

        Assert.Equal(HttpStatusCode.OK, batchResp.StatusCode);
        var batchItems = await TestHostHarness.ReadJsonAsync(batchResp, HostJsonContext.Default.ListBatchProbeItem);
        Assert.NotNull(batchItems);
        Assert.Equal(3, batchItems.Count);
        Assert.All(batchItems, item => Assert.Equal(zoneA, item.NetworkZone));
        Assert.DoesNotContain(batchItems, static item => item.DeviceId == "ZONE_B_OK");

        var byId = batchItems.ToDictionary(static i => i.DeviceId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ReaderProbeStatus.Success, byId["ZONE_A_OK"].Result.Status);
        Assert.True(byId["ZONE_A_OK"].Result.LatencyMs >= 0);
        Assert.Equal(ReaderProbeStatus.ConnectionRefused, byId["ZONE_A_REFUSED"].Result.Status);
        Assert.Equal(ReaderProbeStatus.LocalBindFailed, byId["ZONE_A_BADBIND"].Result.Status);
    }

    private static int GetGuaranteedClosedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool ContainsCjkCharacters(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] >= '\u4E00' && text[i] <= '\u9FFF')
            {
                return true;
            }
        }

        return false;
    }
}

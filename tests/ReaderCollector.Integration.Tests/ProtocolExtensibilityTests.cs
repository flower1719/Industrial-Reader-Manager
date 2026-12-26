using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ReaderCollector.Application.Models;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class ProtocolExtensibilityTests
{
    private const string MockProtocolKey = "Mock.TcpClient";

    [Fact]
    public async Task StaticProtocolRegistration_MockTcpClient_IntegratesEndToEndWithoutModifyingAppOrHost()
    {
        var createdClients = new ConcurrentDictionary<string, MockTcpReaderClient>(StringComparer.OrdinalIgnoreCase);

        await using var harness = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.AddCodeReaderProtocol(MockProtocolKey, options =>
            {
                var client = new MockTcpReaderClient(options);
                createdClients[options.DeviceId] = client;
                return client;
            });
        });

        await harness.InitializeAuthAsync();

        // 1. Verify GET /api/protocols exposes the statically registered Mock.TcpClient protocol.
        var protocols = await harness.GetJsonAsync(
            "/api/protocols",
            HostJsonContext.Default.ListString);
        Assert.Contains(MockProtocolKey, protocols);
        Assert.Contains(ProtocolKeys.GenericTcpClient, protocols);

        // 2. Create a device configured with protocolKey = "Mock.TcpClient".
        const string deviceId = "MOCK_READER_01";
        var createRequest = new DeviceUpsertModel
        {
            DeviceId = deviceId,
            DeviceName = "扩展协议验收读码器",
            NetworkZone = "协议解耦测试区",
            ProtocolKey = MockProtocolKey,
            Host = "127.0.0.1",
            Port = 14321,
            IsEnabled = true
        };

        using (var createResp = await harness.PostJsonAsync(
            "/api/devices",
            createRequest,
            HostJsonContext.Default.DeviceUpsertModel))
        {
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var createdSnapshot = await TestHostHarness.ReadJsonAsync(createResp, HostJsonContext.Default.DeviceSnapshot);
            Assert.NotNull(createdSnapshot);
            Assert.Equal(MockProtocolKey, createdSnapshot.ProtocolKey);
        }

        // Wait until the Mock client is created and connected.
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                if (!createdClients.ContainsKey(deviceId))
                {
                    return false;
                }

                var snap = await harness.GetJsonAsync(
                    $"/api/devices/{deviceId}",
                    HostJsonContext.Default.DeviceSnapshot);
                return snap.State == ReaderConnectionState.Connected;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Mock.TcpClient device did not reach Connected state.");

        var mockClient = createdClients[deviceId];

        // 3. Emit 3 valid barcodes + 1 NoRead.
        await mockClient.EmitBarcodeAsync("MOCK-BARCODE-001", isNoRead: false);
        await mockClient.EmitBarcodeAsync("MOCK-BARCODE-002", isNoRead: false);
        await mockClient.EmitBarcodeAsync("MOCK-BARCODE-003", isNoRead: false);
        await mockClient.EmitBarcodeAsync("NoRead", isNoRead: true);

        // 4. Wait for pipeline flush to persist all 4 records and update runtime stats.
        await TestHostHarness.WaitUntilAsync(
            async () =>
            {
                var paged = await harness.GetJsonAsync(
                    $"/api/logs/barcodes?deviceId={deviceId}&page=1&pageSize=20",
                    HostJsonContext.Default.PagedResultBarcodeRecord);
                return paged.TotalCount == 4;
            },
            TimeSpan.FromSeconds(5),
            failureMessage: "Expected 4 persisted barcode records from Mock.TcpClient.");

        // 5. Verify device statistics: todayOkCount == 3, todayNoReadCount == 1, readRatePercent == 75.
        var snapshot = await harness.GetJsonAsync(
            $"/api/devices/{deviceId}",
            HostJsonContext.Default.DeviceSnapshot);
        Assert.Equal(MockProtocolKey, snapshot.ProtocolKey);
        Assert.Equal(ReaderConnectionState.Connected, snapshot.State);
        Assert.Equal(3, snapshot.TodayOkCount);
        Assert.Equal(1, snapshot.TodayNoReadCount);
        Assert.Equal(75.0, snapshot.ReadRatePercent);

        // 6. Verify GET /api/logs/barcodes returns all 4 persisted records with accurate flags.
        var barcodesResult = await harness.GetJsonAsync(
            $"/api/logs/barcodes?deviceId={deviceId}&page=1&pageSize=20",
            HostJsonContext.Default.PagedResultBarcodeRecord);
        Assert.Equal(4, barcodesResult.TotalCount);
        Assert.Equal(4, barcodesResult.Items.Count);

        var okBarcodes = barcodesResult.Items
            .Where(static r => !r.IsNoRead)
            .Select(static r => r.Barcode)
            .OrderBy(static b => b, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["MOCK-BARCODE-001", "MOCK-BARCODE-002", "MOCK-BARCODE-003"], okBarcodes);

        var noReadRecord = Assert.Single(barcodesResult.Items, static r => r.IsNoRead);
        Assert.Equal("NoRead", noReadRecord.Barcode);
        Assert.Equal("协议解耦测试区", noReadRecord.NetworkZone);
    }

    private sealed class MockTcpReaderClient : ICodeReaderClient
    {
        private readonly DeviceProtocolOptions _options;
        private int _state = (int)ReaderConnectionState.Disconnected;

        public MockTcpReaderClient(DeviceProtocolOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public string DeviceId => _options.DeviceId;
        public string ProtocolKey => MockProtocolKey;
        public ReaderConnectionState State => (ReaderConnectionState)Volatile.Read(ref _state);

        public event Func<ReaderMessage, ValueTask>? MessageReceived;
        public event Func<ReaderStateChangedEvent, ValueTask>? StateChanged;
        public event Func<ReaderProtocolErrorEvent, ValueTask>? ProtocolError;

        public Task StartAsync(CancellationToken cancellationToken) =>
            SetStateAsync(ReaderConnectionState.Connected, "Mock connected");

        public Task StopAsync(CancellationToken cancellationToken) =>
            SetStateAsync(ReaderConnectionState.Disconnected, "Mock stopped");

        public async Task ReconnectAsync(CancellationToken cancellationToken)
        {
            await SetStateAsync(ReaderConnectionState.Reconnecting, "Mock reconnecting").ConfigureAwait(false);
            await SetStateAsync(ReaderConnectionState.Connected, "Mock reconnected").ConfigureAwait(false);
        }

        public Task<bool> SendCommandAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            Task.FromResult(State == ReaderConnectionState.Connected);

        public Task<ReaderProbeResult> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ReaderProbeResult(
                ReaderProbeStatus.Success,
                1,
                $"{_options.Host}:{_options.Port}",
                "Mock 协议探测成功。"));

        public async Task EmitBarcodeAsync(string barcode, bool isNoRead = false, byte[]? rawBytes = null)
        {
            var rawPayload = barcode + "\r\n";
            var bytes = rawBytes ?? Encoding.ASCII.GetBytes(rawPayload);
            var msg = new ReaderMessage(
                DeviceId,
                ProtocolKey,
                rawPayload,
                barcode,
                isNoRead,
                bytes,
                DateTimeOffset.UtcNow);

            var handler = MessageReceived;
            if (handler is not null)
            {
                await handler(msg).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            _ = ProtocolError;
            return ValueTask.CompletedTask;
        }

        private async Task SetStateAsync(ReaderConnectionState next, string reason)
        {
            var previous = (ReaderConnectionState)Interlocked.Exchange(ref _state, (int)next);
            if (previous == next)
            {
                return;
            }

            var handler = StateChanged;
            if (handler is not null)
            {
                await handler(new ReaderStateChangedEvent(
                    DeviceId,
                    previous,
                    next,
                    reason,
                    DateTimeOffset.UtcNow)).ConfigureAwait(false);
            }
        }
    }
}

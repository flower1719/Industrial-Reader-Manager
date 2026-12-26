using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Models;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class DeviceConnectionTimeTests
{
    private const string DevicePath = "/api/devices/CLOCK_01";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task NeverConnected_AndFailedInitialAttempts_HaveNoConnectionHistory()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await server.StopAndDropClientsAsync();
        await using var host = await TestHostHarness.StartAsync();
        await host.InitializeAuthAsync();
        await CreateAsync(host, server, enabled: false);

        // A missing JSON property must not silently pass as a null DTO default.
        using var json = JsonDocument.Parse(await host.Client.GetStringAsync(DevicePath));
        foreach (var name in new[] { "firstConnectedAt", "lastConnectedAt", "lastDisconnectedAt" })
        {
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty(name).ValueKind);
        }

        await PostActionAsync(host, "enable");
        AssertEmptyHistory(await WaitForStateAsync(host, ReaderConnectionState.Reconnecting));
        await server.RestartAsync();
        var connected = await WaitForStateAsync(host, ReaderConnectionState.Connected);
        Assert.NotNull(connected.FirstConnectedAt);
        Assert.Equal(connected.FirstConnectedAt, connected.LastConnectedAt);
        Assert.Null(connected.LastDisconnectedAt);
    }

    [Fact]
    public async Task UnexpectedDrop_RecordsOneTimeThroughRetries_AndRetainsItOnRecovery()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        using var retries = new FailedConnectionMonitor();
        await using var host = await TestHostHarness.StartAsync(builder => builder.Logging.AddProvider(retries));
        await host.InitializeAuthAsync();
        await CreateAsync(host, server);
        await server.WaitForClientConnectedAsync(Timeout);
        var first = await WaitForStateAsync(host, ReaderConnectionState.Connected);
        Assert.NotNull(first.FirstConnectedAt);
        Assert.Null(first.LastDisconnectedAt);

        await server.StopAndDropClientsAsync();
        var outage = await WaitForStateAsync(host, ReaderConnectionState.Reconnecting);
        Assert.NotNull(outage.LastDisconnectedAt);
        Assert.True(outage.LastDisconnectedAt >= first.FirstConnectedAt);
        Assert.Equal(first.LastConnectedAt, outage.LastConnectedAt);

        // Repeated attempts remain in Reconnecting and do not emit new state events.
        await retries.TwoFailures.WaitAsync(Timeout);
        var duringRetry = Assert.Single(await host.GetJsonAsync("/api/devices", HostJsonContext.Default.ListDeviceSnapshot));
        AssertSameHistory(outage, duringRetry);

        await server.RestartAsync();
        await server.WaitForClientConnectedAsync(Timeout, minTotalAccepted: 2);
        var recovered = await WaitForStateAsync(host, ReaderConnectionState.Connected);
        Assert.Equal(first.FirstConnectedAt, recovered.FirstConnectedAt);
        Assert.Equal(outage.LastDisconnectedAt, recovered.LastDisconnectedAt);
        Assert.True(recovered.LastConnectedAt > outage.LastDisconnectedAt);
        AssertSameHistory(recovered, Assert.Single(await host.GetJsonAsync("/api/devices", HostJsonContext.Default.ListDeviceSnapshot)));

        await server.StopAndDropClientsAsync();
        var nextOutage = await WaitForStateAsync(host, ReaderConnectionState.Reconnecting);
        Assert.True(nextOutage.LastDisconnectedAt > outage.LastDisconnectedAt);
        Assert.Equal(recovered.LastConnectedAt, nextOutage.LastConnectedAt);
    }

    [Fact]
    public async Task OperatorReconnectAndDisable_DoNotRecordAnOutage()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        await using var host = await TestHostHarness.StartAsync();
        await host.InitializeAuthAsync();
        await CreateAsync(host, server);
        await server.WaitForClientConnectedAsync(Timeout);
        var initial = await WaitForStateAsync(host, ReaderConnectionState.Connected);

        await PostActionAsync(host, "reconnect");
        await server.WaitForClientConnectedAsync(Timeout, minTotalAccepted: 2);
        var reconnected = await WaitForStateAsync(host, ReaderConnectionState.Connected);
        Assert.Equal(initial.FirstConnectedAt, reconnected.FirstConnectedAt);
        Assert.True(reconnected.LastConnectedAt >= initial.LastConnectedAt);
        Assert.Null(reconnected.LastDisconnectedAt);

        await PostActionAsync(host, "disable");
        AssertSameHistory(reconnected, await WaitForStateAsync(host, ReaderConnectionState.Disabled));
    }

    [Fact]
    public async Task HostRestart_PreservesHistory_AndReusingDeletedIdStartsFresh()
    {
        await using var server = await VirtualTcpReaderServer.StartNewAsync();
        var accessKey = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), $"rc-time-{Guid.NewGuid():N}");
        try
        {
            DeviceSnapshot saved;
            await using (var host = await TestHostHarness.StartAsync(existingTempRoot: root, deleteTempRootOnDispose: false))
            {
                await host.InitializeAuthAsync(accessKey);
                await CreateAsync(host, server);
                await server.WaitForClientConnectedAsync(Timeout);
                await WaitForStateAsync(host, ReaderConnectionState.Connected);
                await server.StopAndDropClientsAsync();
                var outage = await WaitForStateAsync(host, ReaderConnectionState.Reconnecting);
                Assert.NotNull(outage.LastDisconnectedAt);
                await server.RestartAsync();
                saved = await WaitForStateAsync(host, ReaderConnectionState.Connected);
                Assert.Equal(outage.LastDisconnectedAt, saved.LastDisconnectedAt);
                Assert.True(saved.LastConnectedAt > saved.FirstConnectedAt);
            }

            // Stop the listener after host shutdown so startup cannot replace the last success.
            await server.StopAndDropClientsAsync();
            await using (var host = await TestHostHarness.StartAsync(existingTempRoot: root, deleteTempRootOnDispose: false))
            {
                using var login = await host.LoginAsync(accessKey);
                login.EnsureSuccessStatusCode();
                AssertSameHistory(saved, await WaitForStateAsync(host, ReaderConnectionState.Reconnecting));
                using var delete = await host.Client.DeleteAsync(DevicePath);
                delete.EnsureSuccessStatusCode();
                await CreateAsync(host, server, enabled: false);
                AssertEmptyHistory(await WaitForStateAsync(host, ReaderConnectionState.Disabled));
            }

            await using var reopened = await TestHostHarness.StartAsync(existingTempRoot: root, deleteTempRootOnDispose: false);
            using var relogin = await reopened.LoginAsync(accessKey);
            relogin.EnsureSuccessStatusCode();
            AssertEmptyHistory(await WaitForStateAsync(reopened, ReaderConnectionState.Disabled));
        }
        finally
        {
            TestHostHarness.DeleteDirectorySafe(root);
        }
    }

    private static async Task CreateAsync(TestHostHarness host, VirtualTcpReaderServer server, bool enabled = true)
    {
        using var response = await host.PostJsonAsync("/api/devices", new DeviceUpsertModel
        {
            DeviceId = "CLOCK_01",
            DeviceName = "连接时间测试",
            Host = "127.0.0.1",
            Port = server.Port,
            IsEnabled = enabled,
            ConnectTimeoutMs = 400,
            MaxReconnectDelayMs = 150
        }, HostJsonContext.Default.DeviceUpsertModel);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task PostActionAsync(TestHostHarness host, string action)
    {
        using var response = await host.Client.PostAsync($"{DevicePath}/{action}", content: null);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<DeviceSnapshot> WaitForStateAsync(TestHostHarness host, ReaderConnectionState state)
    {
        DeviceSnapshot? snapshot = null;
        await TestHostHarness.WaitUntilAsync(async () =>
        {
            snapshot = await host.GetJsonAsync(DevicePath, HostJsonContext.Default.DeviceSnapshot);
            return snapshot.State == state;
        }, Timeout, failureMessage: $"Expected CLOCK_01 to reach {state}.");
        Assert.NotNull(snapshot);
        return snapshot;
    }

    private static void AssertEmptyHistory(DeviceSnapshot snapshot)
    {
        Assert.Null(snapshot.FirstConnectedAt);
        Assert.Null(snapshot.LastConnectedAt);
        Assert.Null(snapshot.LastDisconnectedAt);
    }

    private static void AssertSameHistory(DeviceSnapshot expected, DeviceSnapshot actual)
    {
        Assert.Equal(expected.FirstConnectedAt, actual.FirstConnectedAt);
        Assert.Equal(expected.LastConnectedAt, actual.LastConnectedAt);
        Assert.Equal(expected.LastDisconnectedAt, actual.LastDisconnectedAt);
    }

    private sealed class FailedConnectionMonitor : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _twoFailures = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _failed;

        public Task TwoFailures => _twoFailures.Task;
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "ClientConnectFailed" && Interlocked.Increment(ref _failed) == 2)
            {
                _twoFailures.TrySetResult();
            }
        }
    }
}

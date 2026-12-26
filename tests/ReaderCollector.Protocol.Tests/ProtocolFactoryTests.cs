using ReaderCollector.Protocol.Dahua;
using Xunit;

namespace ReaderCollector.Protocol.Tests;

public sealed class ProtocolFactoryTests
{
    [Fact]
    public void DefaultFactory_ExposesDahuaTcpClientProtocol()
    {
        var factory = new CodeReaderProtocolFactory();

        Assert.Contains(ProtocolKeys.DahuaTcpClient, factory.SupportedProtocols);
    }

    [Theory]
    [InlineData("Dahua.TcpClient")]
    [InlineData("dahua.tcpclient")]
    [InlineData("DAHUA.TCPCLIENT")]
    [InlineData("  dAhUa.TcPcLiEnT  ")]
    public async Task Create_DahuaTcpClient_IsCaseInsensitive(string protocolKey)
    {
        var factory = new CodeReaderProtocolFactory();
        var options = new DeviceProtocolOptions
        {
            DeviceId = "DEV-01",
            ProtocolKey = protocolKey,
            Host = "127.0.0.1",
            Port = 4321
        };

        await using ICodeReaderClient client = factory.Create(options);

        Assert.IsType<DahuaTcpReaderClient>(client);
        Assert.Equal("DEV-01", client.DeviceId);
        Assert.Equal(protocolKey, client.ProtocolKey);
    }

    [Theory]
    [InlineData("Unknown.Protocol")]
    [InlineData("Keyence.TcpClient")]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_UnknownOrEmptyProtocol_ThrowsNotSupportedException(string protocolKey)
    {
        var factory = new CodeReaderProtocolFactory();
        var options = new DeviceProtocolOptions
        {
            DeviceId = "DEV-UNKNOWN",
            ProtocolKey = protocolKey,
            Host = "127.0.0.1",
            Port = 4321
        };

        var ex = Assert.Throws<NotSupportedException>(() => factory.Create(options));
        Assert.Contains(ProtocolKeys.DahuaTcpClient, ex.Message);
    }

    [Fact]
    public void Create_NullOptions_ThrowsArgumentNullException()
    {
        var factory = new CodeReaderProtocolFactory();

        Assert.Throws<ArgumentNullException>(() => factory.Create(null!));
    }

    [Fact]
    public async Task CustomStaticRegistration_ExposesProtocolAndCreatesCustomClientWithoutReflection()
    {
        var registration = new ProtocolRegistration(
            "Mock.TcpClient",
            static opts => new FakeCodeReaderClient(opts));

        var factory = new CodeReaderProtocolFactory(registrations: [registration]);

        Assert.Contains(ProtocolKeys.DahuaTcpClient, factory.SupportedProtocols);
        Assert.Contains("Mock.TcpClient", factory.SupportedProtocols);

        var options = new DeviceProtocolOptions
        {
            DeviceId = "MOCK-01",
            ProtocolKey = "mock.tcpclient",
            Host = "127.0.0.1",
            Port = 5000
        };

        await using ICodeReaderClient client = factory.Create(options);

        var fake = Assert.IsType<FakeCodeReaderClient>(client);
        Assert.Equal("MOCK-01", fake.DeviceId);
        Assert.Equal("mock.tcpclient", fake.ProtocolKey);
        Assert.Same(options, fake.Options);
    }

    [Fact]
    public void Constructor_InvalidRegistration_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new CodeReaderProtocolFactory(registrations: [null!]));

        Assert.Throws<ArgumentException>(() =>
            new CodeReaderProtocolFactory(registrations: [new ProtocolRegistration("   ", static o => new FakeCodeReaderClient(o))]));

        Assert.Throws<ArgumentNullException>(() =>
            new CodeReaderProtocolFactory(registrations: [new ProtocolRegistration("Mock.TcpClient", null!)]));
    }

    private sealed class FakeCodeReaderClient(DeviceProtocolOptions options) : ICodeReaderClient
    {
        public DeviceProtocolOptions Options { get; } = options;
        public string DeviceId => Options.DeviceId;
        public string ProtocolKey => Options.ProtocolKey;
        public ReaderConnectionState State => ReaderConnectionState.Disconnected;

        public event Func<ReaderMessage, ValueTask>? MessageReceived
        {
            add { }
            remove { }
        }

        public event Func<ReaderStateChangedEvent, ValueTask>? StateChanged
        {
            add { }
            remove { }
        }

        public event Func<ReaderProtocolErrorEvent, ValueTask>? ProtocolError
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ReconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> SendCommandAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<ReaderProbeResult> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ReaderProbeResult(
                ReaderProbeStatus.Success,
                0,
                $"{Options.Host}:{Options.Port}",
                "Mock probe succeeded."));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

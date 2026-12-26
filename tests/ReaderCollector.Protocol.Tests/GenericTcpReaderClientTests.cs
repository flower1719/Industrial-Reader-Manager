using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using ReaderCollector.Protocol.Tcp;
using Xunit;

namespace ReaderCollector.Protocol.Tests;

public sealed class GenericTcpReaderClientTests
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task NormalBarcodeDelivery_PopulatesAllMessageFields()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-NORMAL", server.Port);
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        DateTimeOffset beforeSend = DateTimeOffset.UtcNow.AddSeconds(-1);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        const string payloadText = " DEMO_CODE_0001 \t";
        await SendAsciiAsync(peer, payloadText + "\r\n");

        ReaderMessage message = await harness.ReadMessageAsync(DefaultTimeout);

        Assert.Equal("DEV-NORMAL", message.DeviceId);
        Assert.Equal(ProtocolKeys.GenericTcpClient, message.ProtocolKey);
        Assert.Equal(payloadText, message.RawPayload);
        Assert.Equal("DEMO_CODE_0001", message.Barcode);
        Assert.False(message.IsNoRead);
        Assert.Equal(Encoding.ASCII.GetBytes(payloadText), message.RawBytes);
        Assert.True(message.ReceivedAt >= beforeSend);
        Assert.True(message.ReceivedAt <= DateTimeOffset.UtcNow.AddSeconds(1));

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StickyPackets_SingleWriteWithThreeFrames_EmitsThreeOrderedMessages()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-STICKY", server.Port);
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        await SendAsciiAsync(peer, "BC001\r\nBC002\r\nBC003\r\n");

        ReaderMessage first = await harness.ReadMessageAsync(DefaultTimeout);
        ReaderMessage second = await harness.ReadMessageAsync(DefaultTimeout);
        ReaderMessage third = await harness.ReadMessageAsync(DefaultTimeout);

        Assert.Equal(["BC001", "BC002", "BC003"], [first.Barcode, second.Barcode, third.Barcode]);
        Assert.False(first.IsNoRead);
        Assert.False(second.IsNoRead);
        Assert.False(third.IsNoRead);

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task FragmentedHalfPackets_SplitAcrossDelayedWrites_EmitsSingleCleanMessage()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-FRAG", server.Port);
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        await SendAsciiAsync(peer, "DE");
        await Task.Delay(25);
        await SendAsciiAsync(peer, "MO001");
        await Task.Delay(25);
        await SendAsciiAsync(peer, "\r");
        await Task.Delay(25);
        await SendAsciiAsync(peer, "\n");

        ReaderMessage message = await harness.ReadMessageAsync(DefaultTimeout);

        Assert.Equal("DEMO001", message.Barcode);
        Assert.Equal("DEMO001", message.RawPayload);
        Assert.False(message.IsNoRead);
        Assert.False(harness.TryReadMessage(out _));

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CustomHexHeaderAndTailDelimiter_ValidEmitsAndMismatchFiresProtocolErrorOnly()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-HEX", server.Port) with
        {
            HeaderPrefix = "HEX:02",
            TailDelimiter = "HEX:03"
        };
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        byte[] validFrame = [0x02, .. Encoding.ASCII.GetBytes("CODE_OK"), 0x03];
        await SendBytesAsync(peer, validFrame);

        ReaderMessage firstMessage = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("CODE_OK", firstMessage.Barcode);
        Assert.Equal("CODE_OK", firstMessage.RawPayload);
        Assert.Equal([0x02, .. Encoding.ASCII.GetBytes("CODE_OK")], firstMessage.RawBytes);
        Assert.False(firstMessage.IsNoRead);

        byte[] mismatchedFrame = [.. Encoding.ASCII.GetBytes("NO_HDR"), 0x03];
        byte[] followUpValidFrame = [0x02, .. Encoding.ASCII.GetBytes("CODE_AFTER"), 0x03];
        await SendBytesAsync(peer, [.. mismatchedFrame, .. followUpValidFrame]);

        ReaderProtocolErrorEvent protocolError = await harness.ReadProtocolErrorAsync(DefaultTimeout);
        Assert.Equal("DEV-HEX", protocolError.DeviceId);
        Assert.Equal(ProtocolKeys.GenericTcpClient, protocolError.ProtocolKey);
        Assert.Equal("HEADER_MISMATCH", protocolError.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(protocolError.Message));

        // The next received message must be CODE_AFTER, proving NO_HDR never emitted MessageReceived.
        ReaderMessage secondMessage = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("CODE_AFTER", secondMessage.Barcode);

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NoReadDetection_MatchesConfiguredTokensCaseInsensitively()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-NOREAD", server.Port) with
        {
            NoReadTokens = "NoRead,NG"
        };
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        await SendAsciiAsync(peer, "noread\r\nNG\r\nDEMO_CODE_0001\r\n");

        ReaderMessage msg1 = await harness.ReadMessageAsync(DefaultTimeout);
        ReaderMessage msg2 = await harness.ReadMessageAsync(DefaultTimeout);
        ReaderMessage msg3 = await harness.ReadMessageAsync(DefaultTimeout);

        Assert.Equal("noread", msg1.Barcode);
        Assert.True(msg1.IsNoRead);

        Assert.Equal("NG", msg2.Barcode);
        Assert.True(msg2.IsNoRead);

        Assert.Equal("DEMO_CODE_0001", msg3.Barcode);
        Assert.False(msg3.IsNoRead);

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SilenceTimeoutFraming_EmitsFramesWithoutAbortingSocket()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-SILENCE", server.Port) with
        {
            TailDelimiter = string.Empty,
            FrameTimeoutMs = 80
        };
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        await SendAsciiAsync(peer, "PART1");
        await Task.Delay(15);
        await SendAsciiAsync(peer, "PART2");
        await Task.Delay(200);

        ReaderMessage firstFrame = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("PART1PART2", firstFrame.Barcode);
        Assert.Equal(ReaderConnectionState.Connected, client.State);

        // Sending on the same TCP connection verifies the 2-stage Pipe silence timer never aborted the socket.
        await SendAsciiAsync(peer, "SECOND_FRAME");

        ReaderMessage secondFrame = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("SECOND_FRAME", secondFrame.Barcode);
        Assert.Equal(ReaderConnectionState.Connected, client.State);
        Assert.DoesNotContain(
            harness.RecordedStates,
            static evt => evt.CurrentState == ReaderConnectionState.Reconnecting);

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MaxFrameBytesOverflow_FiresFrameOverflowAndRecoversForNextFrame()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-OVERFLOW", server.Port) with
        {
            MaxFrameBytes = 4096,
            TailDelimiter = "\\r\\n"
        };
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        byte[] oversizedPayload = new byte[6000];
        Array.Fill(oversizedPayload, (byte)'X');
        byte[] recoveryTail = Encoding.ASCII.GetBytes("\r\nRECOVERED_CODE\r\n");

        await SendBytesAsync(peer, [.. oversizedPayload, .. recoveryTail]);

        ReaderProtocolErrorEvent error = await harness.ReadProtocolErrorAsync(DefaultTimeout);
        Assert.Equal("FRAME_OVERFLOW", error.ErrorCode);
        Assert.Equal("DEV-OVERFLOW", error.DeviceId);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));

        ReaderMessage recovered = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("RECOVERED_CODE", recovered.Barcode);
        Assert.False(recovered.IsNoRead);

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AutoReconnectOnDisconnect_AndManualReconnectAsync_RecoverSeamlessly()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-RECONNECT", server.Port) with
        {
            MaxReconnectDelayMs = 200
        };
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        await client.StartAsync(CancellationToken.None);
        using TcpClient firstPeer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        await SendAsciiAsync(firstPeer, "INITIAL_CODE\r\n");
        ReaderMessage initialMsg = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("INITIAL_CODE", initialMsg.Barcode);

        // 1. Server drops connection -> client enters Reconnecting and automatically reconnects.
        firstPeer.Close();
        await harness.WaitForStateAsync(ReaderConnectionState.Reconnecting, DefaultTimeout);

        using TcpClient secondPeer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        await SendAsciiAsync(secondPeer, "AFTER_AUTO_RECONNECT\r\n");
        ReaderMessage autoReconnectedMsg = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("AFTER_AUTO_RECONNECT", autoReconnectedMsg.Barcode);

        // 2. Manual ReconnectAsync forces a fresh TCP connection seamlessly.
        EndPoint? secondClientEndPoint = secondPeer.Client.RemoteEndPoint;
        await client.ReconnectAsync(CancellationToken.None);

        await harness.WaitForStateAsync(ReaderConnectionState.Reconnecting, DefaultTimeout);
        using TcpClient thirdPeer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        Assert.NotEqual(secondClientEndPoint, thirdPeer.Client.RemoteEndPoint);

        await SendAsciiAsync(thirdPeer, "AFTER_MANUAL_RECONNECT\r\n");
        ReaderMessage manualReconnectedMsg = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("AFTER_MANUAL_RECONNECT", manualReconnectedMsg.Barcode);

        await client.StopAsync(CancellationToken.None);
        await harness.WaitForStateAsync(ReaderConnectionState.Disconnected, DefaultTimeout);
    }

    [Fact]
    public async Task SendCommandAsync_ReturnsTrueAndDeliversPayloadWhenConnected_ReturnsFalseWhenDisconnected()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-CMD", server.Port);
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        byte[] commandBytes = Encoding.ASCII.GetBytes("TRIG_START\r\n");

        // Before start -> disconnected, must return false.
        bool sentBeforeStart = await client.SendCommandAsync(commandBytes, CancellationToken.None);
        Assert.False(sentBeforeStart);

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        bool sentWhileConnected = await client.SendCommandAsync(commandBytes, CancellationToken.None);
        Assert.True(sentWhileConnected);

        byte[] received = await ReceiveExactBytesAsync(peer, commandBytes.Length, DefaultTimeout);
        Assert.Equal(commandBytes, received);

        await client.StopAsync(CancellationToken.None);
        await harness.WaitForStateAsync(ReaderConnectionState.Disconnected, DefaultTimeout);

        bool sentAfterStop = await client.SendCommandAsync(commandBytes, CancellationToken.None);
        Assert.False(sentAfterStop);
    }

    [Fact]
    public async Task ProbeAsync_ListeningLoopbackServer_ReturnsSuccessWithNonNegativeLatency()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-PROBE-OK", server.Port);
        await using var client = new GenericTcpReaderClient(options);

        ReaderProbeResult result = await client.ProbeAsync(CancellationToken.None);

        Assert.Equal(ReaderProbeStatus.Success, result.Status);
        Assert.True(result.LatencyMs >= 0);
        Assert.Equal($"127.0.0.1:{server.Port}", result.ResolvedEndpoint);
        Assert.False(string.IsNullOrWhiteSpace(result.DiagnosticMessage));
        Assert.Contains("成功", result.DiagnosticMessage);
    }

    [Fact]
    public async Task ProbeAsync_ClosedLoopbackPort_ReturnsConnectionRefused()
    {
        int closedPort;
        using (var ephemeralListener = new TcpListener(IPAddress.Loopback, 0))
        {
            ephemeralListener.Start();
            closedPort = ((IPEndPoint)ephemeralListener.LocalEndpoint).Port;
            ephemeralListener.Stop();
        }

        var options = CreateOptions("DEV-PROBE-REFUSED", closedPort) with
        {
            ConnectTimeoutMs = 5000
        };
        await using var client = new GenericTcpReaderClient(options);

        ReaderProbeResult result = await client.ProbeAsync(CancellationToken.None);

        Assert.Equal(ReaderProbeStatus.ConnectionRefused, result.Status);
        Assert.True(result.LatencyMs >= 0);
        Assert.False(string.IsNullOrWhiteSpace(result.DiagnosticMessage));
        Assert.Contains("拒绝", result.DiagnosticMessage);
    }

    [Theory]
    [InlineData("203.0.113.99")]
    [InlineData("not-an-ip-address")]
    [InlineData("::1")]
    public async Task ProbeAsync_UnavailableOrInvalidLocalBindAddress_ReturnsLocalBindFailed(string localBindAddress)
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-PROBE-BADBIND", server.Port) with
        {
            LocalBindAddress = localBindAddress
        };
        await using var client = new GenericTcpReaderClient(options);

        ReaderProbeResult result = await client.ProbeAsync(CancellationToken.None);

        Assert.Equal(ReaderProbeStatus.LocalBindFailed, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.DiagnosticMessage));
        Assert.Contains("出口网卡绑定失败", result.DiagnosticMessage);
    }

    [Fact]
    public async Task ExplicitLocalBindAddress_Loopback_ProbesAndConnectsCleanly()
    {
        await using var server = new MockTcpReaderServer();
        var options = CreateOptions("DEV-LOCALBIND", server.Port) with
        {
            LocalBindAddress = "127.0.0.1"
        };
        await using var client = new GenericTcpReaderClient(options);
        var harness = new ClientEventHarness(client);

        ReaderProbeResult probe = await client.ProbeAsync(CancellationToken.None);
        Assert.Equal(ReaderProbeStatus.Success, probe.Status);
        Assert.True(probe.LatencyMs >= 0);

        // Drain the probe socket on the server before starting the persistent client session.
        using (TcpClient _ = await server.AcceptClientAsync(DefaultTimeout))
        {
        }

        await client.StartAsync(CancellationToken.None);
        using TcpClient peer = await server.AcceptClientAsync(DefaultTimeout);
        await harness.WaitForStateAsync(ReaderConnectionState.Connected, DefaultTimeout);

        var remoteEndPoint = Assert.IsType<IPEndPoint>(peer.Client.RemoteEndPoint);
        Assert.Equal(IPAddress.Loopback, remoteEndPoint.Address);

        await SendAsciiAsync(peer, "LOCAL_BIND_OK\r\n");
        ReaderMessage message = await harness.ReadMessageAsync(DefaultTimeout);
        Assert.Equal("LOCAL_BIND_OK", message.Barcode);

        await client.StopAsync(CancellationToken.None);
    }

    private static DeviceProtocolOptions CreateOptions(string deviceId, int port) => new()
    {
        DeviceId = deviceId,
        Host = "127.0.0.1",
        Port = port,
        ConnectTimeoutMs = 3000,
        TailDelimiter = "\\r\\n",
        EncodingName = "ASCII",
        NoReadTokens = "NoRead",
        FrameTimeoutMs = 50,
        MaxReconnectDelayMs = 1000,
        MaxFrameBytes = 4096
    };

    private static Task SendAsciiAsync(TcpClient peer, string text) =>
        SendBytesAsync(peer, Encoding.ASCII.GetBytes(text));

    private static async Task SendBytesAsync(TcpClient peer, byte[] data)
    {
        NetworkStream stream = peer.GetStream();
        await stream.WriteAsync(data);
        await stream.FlushAsync();
    }

    private static async Task<byte[]> ReceiveExactBytesAsync(TcpClient peer, int count, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        NetworkStream stream = peer.GetStream();
        byte[] buffer = new byte[count];
        int totalRead = 0;

        while (totalRead < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, count - totalRead), cts.Token);
            if (read == 0)
            {
                throw new EndOfStreamException($"Expected {count} bytes from client but stream closed after {totalRead} bytes.");
            }

            totalRead += read;
        }

        return buffer;
    }

    private sealed class MockTcpReaderServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;

        public MockTcpReaderServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public async Task<TcpClient> AcceptClientAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            TcpClient client = await _listener.AcceptTcpClientAsync(cts.Token);
            client.NoDelay = true;
            return client;
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ClientEventHarness
    {
        private readonly Channel<ReaderMessage> _messages = Channel.CreateUnbounded<ReaderMessage>();
        private readonly Channel<ReaderStateChangedEvent> _states = Channel.CreateUnbounded<ReaderStateChangedEvent>();
        private readonly Channel<ReaderProtocolErrorEvent> _errors = Channel.CreateUnbounded<ReaderProtocolErrorEvent>();
        private readonly Lock _stateHistoryLock = new();
        private readonly List<ReaderStateChangedEvent> _recordedStates = [];

        public ClientEventHarness(ICodeReaderClient client)
        {
            client.MessageReceived += msg =>
            {
                _messages.Writer.TryWrite(msg);
                return ValueTask.CompletedTask;
            };

            client.StateChanged += evt =>
            {
                lock (_stateHistoryLock)
                {
                    _recordedStates.Add(evt);
                }

                _states.Writer.TryWrite(evt);
                return ValueTask.CompletedTask;
            };

            client.ProtocolError += err =>
            {
                _errors.Writer.TryWrite(err);
                return ValueTask.CompletedTask;
            };
        }

        public IReadOnlyList<ReaderStateChangedEvent> RecordedStates
        {
            get
            {
                lock (_stateHistoryLock)
                {
                    return [.. _recordedStates];
                }
            }
        }

        public bool TryReadMessage(out ReaderMessage? message) =>
            _messages.Reader.TryRead(out message);

        public async Task<ReaderMessage> ReadMessageAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            return await _messages.Reader.ReadAsync(cts.Token);
        }

        public async Task<ReaderProtocolErrorEvent> ReadProtocolErrorAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            return await _errors.Reader.ReadAsync(cts.Token);
        }

        public async Task<ReaderStateChangedEvent> WaitForStateAsync(ReaderConnectionState targetState, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (true)
            {
                ReaderStateChangedEvent evt = await _states.Reader.ReadAsync(cts.Token);
                if (evt.CurrentState == targetState)
                {
                    return evt;
                }
            }
        }
    }
}

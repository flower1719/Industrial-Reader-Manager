using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ReaderCollector.Integration.Tests;

/// <summary>
/// Loopback TCP server emulating an industrial smart code reader in TCP Server mode.
/// Supports sticky packets, fragmented sends, forced disconnect fault injection,
/// same-port restart, and connection/disconnect tracking.
/// </summary>
public sealed class VirtualTcpReaderServer : IAsyncDisposable
{
    private readonly Lock _sync = new();
    private readonly List<ClientSession> _activeSessions = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptLoopTask;

    private int _port;
    private int _totalAcceptedConnections;
    private int _clientDisconnectCount;
    private Socket? _latestClientSocket;
    private bool _disposed;

    public int Port => Volatile.Read(ref _port);
    public int TotalAcceptedConnections => Volatile.Read(ref _totalAcceptedConnections);
    public int ClientDisconnectCount => Volatile.Read(ref _clientDisconnectCount);
    public Socket? LatestClientSocket => Volatile.Read(ref _latestClientSocket);

    public int ActiveClientCount
    {
        get
        {
            lock (_sync)
            {
                return _activeSessions.Count;
            }
        }
    }

    public static async Task<VirtualTcpReaderServer> StartNewAsync()
    {
        var server = new VirtualTcpReaderServer();
        await server.StartCoreAsync(requestedPort: 0).ConfigureAwait(false);
        return server;
    }

    public async Task RestartAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var port = Port;
        if (port <= 0)
        {
            throw new InvalidOperationException("Cannot restart server before initial Start.");
        }

        await StopAndDropClientsAsync().ConfigureAwait(false);

        Exception? lastError = null;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                await StartCoreAsync(port).ConfigureAwait(false);
                return;
            }
            catch (SocketException ex)
            {
                lastError = ex;
                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Failed to restart VirtualTcpReaderServer on port {port}.",
            lastError);
    }

    public async Task StopAndDropClientsAsync()
    {
        TcpListener? listenerToStop;
        CancellationTokenSource? ctsToCancel;
        Task? acceptTask;
        ClientSession[] sessionsToDrop;

        lock (_sync)
        {
            listenerToStop = _listener;
            _listener = null;
            ctsToCancel = _acceptCts;
            _acceptCts = null;
            acceptTask = _acceptLoopTask;
            _acceptLoopTask = null;

            sessionsToDrop = _activeSessions.ToArray();
            _activeSessions.Clear();
        }

        if (ctsToCancel is not null)
        {
            try
            {
                await ctsToCancel.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        if (listenerToStop is not null)
        {
            try
            {
                listenerToStop.Stop();
            }
            catch
            {
                // Ignore listener stop errors.
            }
        }

        // Forcibly abort client sockets with TCP RST so clients observe immediate disconnect
        // and the server port is freed without TIME_WAIT.
        foreach (var session in sessionsToDrop)
        {
            session.ForceAbort();
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore expected cancellation.
            }
        }

        ctsToCancel?.Dispose();
    }

    public async Task WaitForClientConnectedAsync(
        TimeSpan timeout,
        int minTotalAccepted = 1,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (TotalAcceptedConnections >= minTotalAccepted && ActiveClientCount > 0)
            {
                return;
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        if (TotalAcceptedConnections >= minTotalAccepted && ActiveClientCount > 0)
        {
            return;
        }

        throw new TimeoutException(
            $"VirtualTcpReaderServer on port {Port} did not reach >= {minTotalAccepted} accepted active client(s) within {timeout.TotalSeconds:F1}s (accepted={TotalAcceptedConnections}, active={ActiveClientCount}).");
    }

    public Task SendAsciiAsync(string text, CancellationToken ct = default) =>
        SendRawAsync(Encoding.ASCII.GetBytes(text), ct);

    public async Task SendRawAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var socket = GetActiveSocket()
                ?? throw new InvalidOperationException($"No connected client on VirtualTcpReaderServer port {Port}.");

            var remaining = payload;
            while (!remaining.IsEmpty)
            {
                var sent = await socket.SendAsync(remaining, SocketFlags.None, ct).ConfigureAwait(false);
                if (sent <= 0)
                {
                    throw new IOException($"Socket send returned 0 on port {Port}.");
                }

                remaining = remaining.Slice(sent);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAndDropClientsAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    private Task StartCoreAsync(int requestedPort)
    {
        var listener = new TcpListener(IPAddress.Loopback, requestedPort);
        listener.Server.NoDelay = true;
        listener.Start(backlog: 64);

        var assignedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        Volatile.Write(ref _port, assignedPort);

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _listener = listener;
            _acceptCts = cts;
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket clientSocket;
                try
                {
                    clientSocket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }

                clientSocket.NoDelay = true;
                var session = new ClientSession(clientSocket);

                lock (_sync)
                {
                    if (ct.IsCancellationRequested)
                    {
                        session.ForceAbort();
                        break;
                    }

                    _activeSessions.Add(session);
                    Volatile.Write(ref _latestClientSocket, clientSocket);
                    Interlocked.Increment(ref _totalAcceptedConnections);
                }

                _ = Task.Run(() => MonitorClientDisconnectAsync(session, ct), CancellationToken.None);
            }
        }
        catch
        {
            // Accept loop terminating.
        }
    }

    private async Task MonitorClientDisconnectAsync(ClientSession session, CancellationToken ct)
    {
        var buffer = new byte[256];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await session.Socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    // Remote client cleanly closed the TCP connection.
                    Interlocked.Increment(ref _clientDisconnectCount);
                    break;
                }
            }
        }
        catch (SocketException) when (!session.AbortedByServer && !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _clientDisconnectCount);
        }
        catch
        {
            // Expected on server-initiated abort or disposal.
        }
        finally
        {
            lock (_sync)
            {
                _activeSessions.Remove(session);
            }

            session.CloseQuietly();
        }
    }

    private Socket? GetActiveSocket()
    {
        lock (_sync)
        {
            for (var i = _activeSessions.Count - 1; i >= 0; i--)
            {
                var candidate = _activeSessions[i].Socket;
                if (candidate.Connected)
                {
                    return candidate;
                }
            }

            return null;
        }
    }

    private sealed class ClientSession
    {
        private int _closed;

        public ClientSession(Socket socket)
        {
            Socket = socket;
        }

        public Socket Socket { get; }
        public bool AbortedByServer { get; private set; }

        public void ForceAbort()
        {
            AbortedByServer = true;
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            try
            {
                Socket.LingerState = new LingerOption(enable: true, seconds: 0);
            }
            catch
            {
                // Ignore if socket already disposed.
            }

            try
            {
                Socket.Close(timeout: 0);
            }
            catch
            {
                // Ignore close errors.
            }

            try
            {
                Socket.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }

        public void CloseQuietly()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            try
            {
                Socket.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }
    }
}

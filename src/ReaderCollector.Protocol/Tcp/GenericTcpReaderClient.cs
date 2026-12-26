using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReaderCollector.Protocol.Diagnostics;
using ReaderCollector.Protocol.Framing;

namespace ReaderCollector.Protocol.Tcp;

public sealed class GenericTcpReaderClient : ICodeReaderClient
{
    private const int InitialReconnectDelayMs = 1000;
    private static readonly char[] BarcodeTrimChars = ['\0', '\r', '\n', ' ', '\t'];

    private readonly DeviceProtocolOptions _options;
    private readonly ILogger _logger;
    private readonly Encoding _encoding;
    private readonly byte[] _headerBytes;
    private readonly byte[] _tailBytes;
    private readonly string[] _noReadTokens;

    private readonly int _connectTimeoutMs;
    private readonly int _frameTimeoutMs;
    private readonly int _keepAliveTimeMs;
    private readonly int _keepAliveIntervalMs;
    private readonly int _keepAliveRetryCount;
    private readonly int _maxReconnectDelayMs;
    private readonly int _initialReconnectDelayMs;
    private readonly int _maxFrameBytes;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Lock _sessionSync = new();

    private CancellationTokenSource? _lifecycleCts;
    private Task? _runLoopTask;
    private CancellationTokenSource? _sessionCts;
    private Socket? _activeSocket;

    private long _reconnectGeneration;
    private bool _resetBackoffRequested;
    private int _state = (int)ReaderConnectionState.Disconnected;
    private int _disposed;

    public GenericTcpReaderClient(DeviceProtocolOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DeviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Port, 65535);

        _options = options;
        _logger = logger ?? NullLogger.Instance;

        _encoding = FramePatternParser.ResolveEncoding(options.EncodingName);
        _headerBytes = FramePatternParser.ParseBytes(options.HeaderPrefix, _encoding);
        _tailBytes = FramePatternParser.ParseBytes(options.TailDelimiter, _encoding);
        _noReadTokens = FramePatternParser.ParseNoReadTokens(options.NoReadTokens);

        _connectTimeoutMs = options.ConnectTimeoutMs > 0 ? options.ConnectTimeoutMs : 5000;
        _frameTimeoutMs = options.FrameTimeoutMs > 0 ? options.FrameTimeoutMs : 50;
        _keepAliveTimeMs = options.KeepAliveTimeMs > 0 ? options.KeepAliveTimeMs : 15000;
        _keepAliveIntervalMs = options.KeepAliveIntervalMs > 0 ? options.KeepAliveIntervalMs : 5000;
        _keepAliveRetryCount = options.KeepAliveRetryCount > 0 ? options.KeepAliveRetryCount : 3;
        _maxReconnectDelayMs = options.MaxReconnectDelayMs > 0 ? options.MaxReconnectDelayMs : 10000;
        _initialReconnectDelayMs = Math.Min(InitialReconnectDelayMs, _maxReconnectDelayMs);
        _maxFrameBytes = options.MaxFrameBytes > 0 ? options.MaxFrameBytes : 4096;
    }

    public string DeviceId => _options.DeviceId;

    public string ProtocolKey => _options.ProtocolKey;

    public ReaderConnectionState State => (ReaderConnectionState)Volatile.Read(ref _state);

    public event Func<ReaderMessage, ValueTask>? MessageReceived;
    public event Func<ReaderStateChangedEvent, ValueTask>? StateChanged;
    public event Func<ReaderProtocolErrorEvent, ValueTask>? ProtocolError;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_runLoopTask is not null && !_runLoopTask.IsCompleted)
            {
                return;
            }

            _lifecycleCts?.Dispose();
            _lifecycleCts = new CancellationTokenSource();

            ProtocolLogMessages.ClientStarting(
                _logger,
                DeviceId,
                _options.Host,
                _options.Port,
                _options.LocalBindAddress);

            var loopToken = _lifecycleCts.Token;
            _runLoopTask = Task.Run(() => RunConnectionLoopAsync(loopToken), CancellationToken.None);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool lockTaken = false;
        try
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockTaken = true;
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently; StopAsync is idempotent.
        }
        finally
        {
            if (lockTaken)
            {
                try
                {
                    _lifecycleLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore if disposed concurrently.
                }
            }
        }
    }

    public Task ReconnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        CancellationTokenSource? sessionToCancel;
        lock (_sessionSync)
        {
            _reconnectGeneration++;
            _resetBackoffRequested = true;
            sessionToCancel = _sessionCts;
        }

        ProtocolLogMessages.ClientManualReconnectTriggered(_logger, DeviceId);

        if (sessionToCancel is not null)
        {
            try
            {
                sessionToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Session already completed and disposed.
            }
        }

        return Task.CompletedTask;
    }

    public async Task<bool> SendCommandAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || State != ReaderConnectionState.Connected)
        {
            return false;
        }

        bool lockTaken = false;
        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockTaken = true;

            Socket? socket;
            lock (_sessionSync)
            {
                socket = _activeSocket;
            }

            if (socket is null || !socket.Connected || State != ReaderConnectionState.Connected)
            {
                return false;
            }

            ReadOnlyMemory<byte> remaining = payload;
            while (!remaining.IsEmpty)
            {
                int sent = await socket.SendAsync(remaining, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                if (sent <= 0)
                {
                    return false;
                }

                remaining = remaining.Slice(sent);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            ProtocolLogMessages.ClientSendFailed(_logger, DeviceId, ex);
            return false;
        }
        finally
        {
            if (lockTaken)
            {
                try
                {
                    _sendLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore if disposed concurrently.
                }
            }
        }
    }

    public async Task<ReaderProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            ConnectAttemptResult attempt = await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (attempt.Socket is not null)
            {
                using (attempt.Socket)
                {
                    SafeShutdown(attempt.Socket);
                }

                var success = new ReaderProbeResult(
                    ReaderProbeStatus.Success,
                    sw.ElapsedMilliseconds,
                    attempt.ResolvedEndpoint,
                    $"TCP 连通性探测成功，耗时 {sw.ElapsedMilliseconds} ms（目标 {attempt.ResolvedEndpoint}）。");

                ProtocolLogMessages.ClientProbeCompleted(
                    _logger,
                    DeviceId,
                    success.Status,
                    success.LatencyMs,
                    success.ResolvedEndpoint);

                return success;
            }

            var failure = new ReaderProbeResult(
                attempt.Status,
                sw.ElapsedMilliseconds,
                attempt.ResolvedEndpoint,
                attempt.DiagnosticMessage);

            ProtocolLogMessages.ClientProbeCompleted(
                _logger,
                DeviceId,
                failure.Status,
                failure.LatencyMs,
                failure.ResolvedEndpoint);

            return failure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var (status, diagnostic) = SocketErrorClassifier.ClassifyException(ex);
            var errorResult = new ReaderProbeResult(
                status,
                sw.ElapsedMilliseconds,
                $"{_options.Host}:{_options.Port}",
                diagnostic);

            ProtocolLogMessages.ClientProbeCompleted(
                _logger,
                DeviceId,
                errorResult.Status,
                errorResult.LatencyMs,
                errorResult.ResolvedEndpoint);

            return errorResult;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        _lifecycleLock.Dispose();
        _sendLock.Dispose();
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? cts = _lifecycleCts;
        Task? runTask = _runLoopTask;
        _lifecycleCts = null;
        _runLoopTask = null;

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        CancellationTokenSource? sessionCts;
        lock (_sessionSync)
        {
            sessionCts = _sessionCts;
        }

        if (sessionCts is not null)
        {
            try
            {
                sessionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        if (runTask is not null)
        {
            try
            {
                await runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Expected cancellation of connection loop.
            }
        }

        cts?.Dispose();

        await TransitionStateAsync(ReaderConnectionState.Disconnected, "Stopped").ConfigureAwait(false);
        ProtocolLogMessages.ClientStopped(_logger, DeviceId);
    }

    private async Task RunConnectionLoopAsync(CancellationToken lifecycleCt)
    {
        int reconnectDelayMs = _initialReconnectDelayMs;
        bool hasAttemptedOnce = false;

        try
        {
            while (!lifecycleCt.IsCancellationRequested)
            {
                CancellationTokenSource sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleCt);
                long iterationGen;
                lock (_sessionSync)
                {
                    if (_resetBackoffRequested)
                    {
                        _resetBackoffRequested = false;
                        reconnectDelayMs = _initialReconnectDelayMs;
                    }

                    iterationGen = _reconnectGeneration;
                    _sessionCts = sessionCts;
                }

                Socket? connectedSocket = null;
                string disconnectReason = string.Empty;
                bool sessionManualReconnect = false;

                try
                {
                    if (!hasAttemptedOnce)
                    {
                        hasAttemptedOnce = true;
                        await TransitionStateAsync(ReaderConnectionState.Connecting, "Connecting to reader")
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await TransitionStateAsync(ReaderConnectionState.Reconnecting, "Reconnecting to reader")
                            .ConfigureAwait(false);
                    }

                    ConnectAttemptResult attempt;
                    try
                    {
                        attempt = await ConnectSocketAsync(sessionCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifecycleCt.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        // ReconnectAsync interrupted an in-flight connect attempt; retry immediately.
                        reconnectDelayMs = _initialReconnectDelayMs;
                        continue;
                    }

                    if (attempt.Socket is null)
                    {
                        ProtocolLogMessages.ClientConnectFailed(
                            _logger,
                            DeviceId,
                            attempt.Status,
                            attempt.DiagnosticMessage,
                            attempt.Exception);

                        await TransitionStateAsync(ReaderConnectionState.Reconnecting, attempt.DiagnosticMessage)
                            .ConfigureAwait(false);

                        int delayToWait = reconnectDelayMs;
                        reconnectDelayMs = Math.Min(reconnectDelayMs * 2, _maxReconnectDelayMs);

                        ProtocolLogMessages.ClientReconnectScheduled(
                            _logger,
                            DeviceId,
                            delayToWait,
                            attempt.DiagnosticMessage);

                        bool interrupted = await WaitBackoffAsync(delayToWait, iterationGen, sessionCts, lifecycleCt)
                            .ConfigureAwait(false);
                        if (interrupted)
                        {
                            reconnectDelayMs = _initialReconnectDelayMs;
                        }

                        continue;
                    }

                    connectedSocket = attempt.Socket;
                    reconnectDelayMs = _initialReconnectDelayMs;
                    ConfigureKeepAlive(connectedSocket);

                    lock (_sessionSync)
                    {
                        _activeSocket = connectedSocket;
                    }

                    ProtocolLogMessages.ClientConnected(
                        _logger,
                        DeviceId,
                        attempt.ResolvedEndpoint,
                        connectedSocket.LocalEndPoint?.ToString());

                    await TransitionStateAsync(
                            ReaderConnectionState.Connected,
                            $"Connected to {attempt.ResolvedEndpoint}")
                        .ConfigureAwait(false);

                    var pipeOptions = new PipeOptions(
                        pauseWriterThreshold: Math.Max(65536, _maxFrameBytes * 4),
                        resumeWriterThreshold: Math.Max(32768, _maxFrameBytes * 2),
                        minimumSegmentSize: 4096,
                        useSynchronizationContext: false);

                    var pipe = new Pipe(pipeOptions);
                    Task<string> fillTask = FillPipeAsync(connectedSocket, pipe.Writer, sessionCts.Token);
                    Task readTask = ReadPipeAsync(pipe.Reader, sessionCts.Token);

                    await Task.WhenAll(fillTask, readTask).ConfigureAwait(false);
                    disconnectReason = fillTask.Result;
                }
                finally
                {
                    lock (_sessionSync)
                    {
                        if (ReferenceEquals(_activeSocket, connectedSocket))
                        {
                            _activeSocket = null;
                        }

                        if (ReferenceEquals(_sessionCts, sessionCts))
                        {
                            _sessionCts = null;
                        }

                        if (_resetBackoffRequested || _reconnectGeneration != iterationGen)
                        {
                            sessionManualReconnect = true;
                            _resetBackoffRequested = false;
                        }
                    }

                    if (connectedSocket is not null)
                    {
                        SafeShutdown(connectedSocket);
                        connectedSocket.Dispose();
                    }

                    sessionCts.Dispose();

                    if (sessionManualReconnect)
                    {
                        reconnectDelayMs = _initialReconnectDelayMs;
                    }
                }

                if (lifecycleCt.IsCancellationRequested)
                {
                    break;
                }

                if (connectedSocket is not null)
                {
                    if (sessionManualReconnect)
                    {
                        reconnectDelayMs = _initialReconnectDelayMs;
                        await TransitionStateAsync(
                                ReaderConnectionState.Reconnecting,
                                "Manual reconnect requested", isManualReconnect: true)
                            .ConfigureAwait(false);
                        continue;
                    }

                    ProtocolLogMessages.ClientDisconnected(_logger, DeviceId, disconnectReason);

                    await TransitionStateAsync(ReaderConnectionState.Reconnecting, disconnectReason)
                        .ConfigureAwait(false);

                    int delayToWait = reconnectDelayMs;
                    reconnectDelayMs = Math.Min(reconnectDelayMs * 2, _maxReconnectDelayMs);

                    ProtocolLogMessages.ClientReconnectScheduled(
                        _logger,
                        DeviceId,
                        delayToWait,
                        disconnectReason);

                    using var backoffCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleCt);
                    long backoffGen;
                    bool immediateRetry = false;
                    lock (_sessionSync)
                    {
                        if (_resetBackoffRequested)
                        {
                            _resetBackoffRequested = false;
                            immediateRetry = true;
                        }

                        backoffGen = _reconnectGeneration;
                        if (!immediateRetry)
                        {
                            _sessionCts = backoffCts;
                        }
                    }

                    if (immediateRetry)
                    {
                        reconnectDelayMs = _initialReconnectDelayMs;
                        continue;
                    }

                    try
                    {
                        bool interrupted = await WaitBackoffAsync(delayToWait, backoffGen, backoffCts, lifecycleCt)
                            .ConfigureAwait(false);
                        if (interrupted)
                        {
                            reconnectDelayMs = _initialReconnectDelayMs;
                        }
                    }
                    finally
                    {
                        lock (_sessionSync)
                        {
                            if (ReferenceEquals(_sessionCts, backoffCts))
                            {
                                _sessionCts = null;
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            await TransitionStateAsync(ReaderConnectionState.Disconnected, "Stopped").ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitBackoffAsync(
        int delayMs,
        long expectedGeneration,
        CancellationTokenSource sessionCts,
        CancellationToken lifecycleCt)
    {
        lock (_sessionSync)
        {
            if (_resetBackoffRequested || _reconnectGeneration != expectedGeneration)
            {
                _resetBackoffRequested = false;
                return true;
            }
        }

        try
        {
            await Task.Delay(delayMs, sessionCts.Token).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException) when (!lifecycleCt.IsCancellationRequested)
        {
            lock (_sessionSync)
            {
                _resetBackoffRequested = false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<ConnectAttemptResult> ConnectSocketAsync(CancellationToken ct)
    {
        string trimmedHost = _options.Host.Trim();
        string fallbackEndpoint = $"{trimmedHost}:{_options.Port}";

        IPAddress? localBindIp = null;
        if (!string.IsNullOrWhiteSpace(_options.LocalBindAddress))
        {
            if (!IPAddress.TryParse(_options.LocalBindAddress.Trim(), out localBindIp))
            {
                return ConnectAttemptResult.Failure(
                    ReaderProbeStatus.LocalBindFailed,
                    fallbackEndpoint,
                    $"出口网卡绑定失败：LocalBindAddress \"{ _options.LocalBindAddress }\" 不是有效的 IP 地址。");
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_connectTimeoutMs);

        IPAddress targetIp;
        if (IPAddress.TryParse(trimmedHost, out var parsedHostIp))
        {
            if (localBindIp is not null && localBindIp.AddressFamily != parsedHostIp.AddressFamily)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(
                    SocketError.AddressFamilyNotSupported,
                    isLocalBind: true);
                return ConnectAttemptResult.Failure(status, fallbackEndpoint, diagnostic);
            }

            targetIp = parsedHostIp;
        }
        else
        {
            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(trimmedHost, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(SocketError.TimedOut, isTimeout: true);
                return ConnectAttemptResult.Failure(status, fallbackEndpoint, diagnostic, ex);
            }
            catch (SocketException ex)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(ex.SocketErrorCode);
                return ConnectAttemptResult.Failure(status, fallbackEndpoint, diagnostic, ex);
            }

            if (addresses.Length == 0)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(SocketError.HostNotFound);
                return ConnectAttemptResult.Failure(status, fallbackEndpoint, diagnostic);
            }

            IPAddress? selected = SelectAddress(addresses, localBindIp?.AddressFamily);
            if (selected is null)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(
                    SocketError.AddressFamilyNotSupported,
                    isLocalBind: true);
                return ConnectAttemptResult.Failure(status, fallbackEndpoint, diagnostic);
            }

            targetIp = selected;
        }

        string resolvedEndpoint = targetIp.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{targetIp}]:{_options.Port}"
            : $"{targetIp}:{_options.Port}";

        var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;

            if (localBindIp is not null)
            {
                try
                {
                    socket.Bind(new IPEndPoint(localBindIp, 0));
                }
                catch (SocketException ex)
                {
                    var (status, diagnostic) = SocketErrorClassifier.Classify(
                        ex.SocketErrorCode,
                        isLocalBind: true);
                    socket.Dispose();
                    return ConnectAttemptResult.Failure(status, resolvedEndpoint, diagnostic, ex);
                }
                catch (Exception ex)
                {
                    var (status, diagnostic) = SocketErrorClassifier.ClassifyException(ex, isLocalBind: true);
                    socket.Dispose();
                    return ConnectAttemptResult.Failure(status, resolvedEndpoint, diagnostic, ex);
                }
            }

            var remoteEndPoint = new IPEndPoint(targetIp, _options.Port);
            try
            {
                await socket.ConnectAsync(remoteEndPoint, timeoutCts.Token).ConfigureAwait(false);
                return ConnectAttemptResult.Success(socket, resolvedEndpoint);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(SocketError.TimedOut, isTimeout: true);
                socket.Dispose();
                return ConnectAttemptResult.Failure(status, resolvedEndpoint, diagnostic, ex);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (SocketException ex)
            {
                var (status, diagnostic) = SocketErrorClassifier.Classify(
                    ex.SocketErrorCode,
                    isLocalBind: false,
                    isTimeout: ex.SocketErrorCode == SocketError.TimedOut);
                socket.Dispose();
                return ConnectAttemptResult.Failure(status, resolvedEndpoint, diagnostic, ex);
            }
            catch (Exception ex)
            {
                var (status, diagnostic) = SocketErrorClassifier.ClassifyException(ex);
                socket.Dispose();
                return ConnectAttemptResult.Failure(status, resolvedEndpoint, diagnostic, ex);
            }
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static IPAddress? SelectAddress(IPAddress[] addresses, AddressFamily? requiredFamily)
    {
        if (requiredFamily.HasValue)
        {
            for (int i = 0; i < addresses.Length; i++)
            {
                if (addresses[i].AddressFamily == requiredFamily.Value)
                {
                    return addresses[i];
                }
            }

            return null;
        }

        for (int i = 0; i < addresses.Length; i++)
        {
            if (addresses[i].AddressFamily == AddressFamily.InterNetwork)
            {
                return addresses[i];
            }
        }

        return addresses[0];
    }

    private void ConfigureKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch (Exception ex)
        {
            ProtocolLogMessages.ClientKeepAliveConfigFailed(_logger, DeviceId, ex);
            return;
        }

        TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveTime, Math.Max(1, _keepAliveTimeMs / 1000));
        TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveInterval, Math.Max(1, _keepAliveIntervalMs / 1000));
        TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveRetryCount, Math.Max(1, _keepAliveRetryCount));
    }

    private void TrySetTcpOption(Socket socket, SocketOptionName optionName, int value)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, optionName, value);
        }
        catch (Exception ex)
        {
            ProtocolLogMessages.ClientKeepAliveConfigFailed(_logger, DeviceId, ex);
        }
    }

    private async Task<string> FillPipeAsync(Socket socket, PipeWriter writer, CancellationToken sessionCt)
    {
        const int minBufferSize = 4096;
        string disconnectReason = "Remote closed connection";

        try
        {
            while (!sessionCt.IsCancellationRequested)
            {
                Memory<byte> memory = writer.GetMemory(minBufferSize);
                int bytesRead = await socket.ReceiveAsync(memory, SocketFlags.None, sessionCt).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    disconnectReason = "Remote closed connection";
                    break;
                }

                writer.Advance(bytesRead);
                FlushResult flushResult = await writer.FlushAsync(sessionCt).ConfigureAwait(false);
                if (flushResult.IsCompleted || flushResult.IsCanceled)
                {
                    disconnectReason = "Pipe reader completed";
                    break;
                }
            }

            if (sessionCt.IsCancellationRequested)
            {
                disconnectReason = "Session cancelled";
            }
        }
        catch (OperationCanceledException)
        {
            disconnectReason = "Session cancelled";
        }
        catch (SocketException ex)
        {
            disconnectReason = $"Socket receive error: {ex.SocketErrorCode}";
        }
        catch (ObjectDisposedException)
        {
            disconnectReason = "Socket disposed";
        }
        catch (Exception ex)
        {
            disconnectReason = $"Receive error: {ex.Message}";
        }
        finally
        {
            await writer.CompleteAsync().ConfigureAwait(false);
        }

        return disconnectReason;
    }

    private Task ReadPipeAsync(PipeReader reader, CancellationToken sessionCt)
    {
        return _tailBytes.Length > 0
            ? ReadPipeDelimiterModeAsync(reader, sessionCt)
            : ReadPipeSilenceModeAsync(reader, sessionCt);
    }

    private async Task ReadPipeDelimiterModeAsync(PipeReader reader, CancellationToken sessionCt)
    {
        bool discardingUntilDelimiter = false;
        int partialDelimiterReserve = _tailBytes.Length - 1;
        long maxUnboundedBuffer = (long)_maxFrameBytes + partialDelimiterReserve;

        try
        {
            while (!sessionCt.IsCancellationRequested)
            {
                ReadResult result = await reader.ReadAsync(sessionCt).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;

                while (true)
                {
                    var seqReader = new SequenceReader<byte>(buffer);
                    if (seqReader.TryReadTo(out ReadOnlySequence<byte> frameSequence, _tailBytes, advancePastDelimiter: true))
                    {
                        buffer = buffer.Slice(seqReader.Position);

                        if (discardingUntilDelimiter)
                        {
                            discardingUntilDelimiter = false;
                            continue;
                        }

                        if (frameSequence.Length > _maxFrameBytes)
                        {
                            await EmitFrameOverflowAsync(frameSequence.Length).ConfigureAwait(false);
                            continue;
                        }

                        byte[] rawBytes = frameSequence.Length == 0 ? [] : frameSequence.ToArray();
                        await ProcessCompleteFrameBytesAsync(rawBytes).ConfigureAwait(false);
                        continue;
                    }

                    if (discardingUntilDelimiter)
                    {
                        if (buffer.Length > partialDelimiterReserve)
                        {
                            buffer = buffer.Slice(buffer.Length - partialDelimiterReserve);
                        }

                        break;
                    }

                    if (buffer.Length > maxUnboundedBuffer)
                    {
                        discardingUntilDelimiter = true;
                        await EmitFrameOverflowAsync(buffer.Length).ConfigureAwait(false);

                        if (buffer.Length > partialDelimiterReserve)
                        {
                            buffer = buffer.Slice(buffer.Length - partialDelimiterReserve);
                        }

                        break;
                    }

                    break;
                }

                reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session stopped or reconnect triggered.
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private async Task ReadPipeSilenceModeAsync(PipeReader reader, CancellationToken sessionCt)
    {
        byte[] frameBuffer = new byte[_maxFrameBytes];
        int bufferedCount = 0;
        bool overflowing = false;

        var timerContext = new SilenceTimerContext(reader, _frameTimeoutMs);
        using var silenceTimer = new Timer(
            static state => ((SilenceTimerContext)state!).OnTimerElapsed(),
            timerContext,
            Timeout.Infinite,
            Timeout.Infinite);
        timerContext.AttachTimer(silenceTimer);

        try
        {
            while (!sessionCt.IsCancellationRequested)
            {
                ReadResult result = await reader.ReadAsync(sessionCt).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;

                if (!buffer.IsEmpty)
                {
                    timerContext.Disarm();

                    if (overflowing)
                    {
                        reader.AdvanceTo(buffer.End);
                    }
                    else if (bufferedCount + buffer.Length > _maxFrameBytes)
                    {
                        long overflowLength = bufferedCount + buffer.Length;
                        bufferedCount = 0;
                        overflowing = true;
                        reader.AdvanceTo(buffer.End);
                        await EmitFrameOverflowAsync(overflowLength).ConfigureAwait(false);
                    }
                    else
                    {
                        buffer.CopyTo(frameBuffer.AsSpan(bufferedCount));
                        bufferedCount += (int)buffer.Length;
                        reader.AdvanceTo(buffer.End);
                    }

                    if (result.IsCompleted)
                    {
                        if (!overflowing && bufferedCount > 0)
                        {
                            byte[] finalBytes = frameBuffer.AsSpan(0, bufferedCount).ToArray();
                            bufferedCount = 0;
                            await ProcessCompleteFrameBytesAsync(finalBytes).ConfigureAwait(false);
                        }

                        break;
                    }

                    if (bufferedCount > 0 || overflowing)
                    {
                        timerContext.Arm();
                    }

                    continue;
                }

                reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted)
                {
                    timerContext.Disarm();
                    if (!overflowing && bufferedCount > 0)
                    {
                        byte[] finalBytes = frameBuffer.AsSpan(0, bufferedCount).ToArray();
                        bufferedCount = 0;
                        await ProcessCompleteFrameBytesAsync(finalBytes).ConfigureAwait(false);
                    }

                    break;
                }

                if (result.IsCanceled)
                {
                    if (!timerContext.ConsumeFired())
                    {
                        // Stale CancelPendingRead from an earlier cycle; keep waiting for current timer or data.
                        continue;
                    }

                    if (overflowing)
                    {
                        overflowing = false;
                        bufferedCount = 0;
                    }
                    else if (bufferedCount > 0)
                    {
                        byte[] frameBytes = frameBuffer.AsSpan(0, bufferedCount).ToArray();
                        bufferedCount = 0;
                        await ProcessCompleteFrameBytesAsync(frameBytes).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session stopped or reconnect triggered.
        }
        finally
        {
            timerContext.MarkDisposing();
            await silenceTimer.DisposeAsync().ConfigureAwait(false);
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask ProcessCompleteFrameBytesAsync(byte[] rawBytes)
    {
        if (rawBytes.Length == 0)
        {
            return;
        }

        ReadOnlySpan<byte> payloadSpan = rawBytes;
        if (_headerBytes.Length > 0)
        {
            if (!payloadSpan.StartsWith(_headerBytes))
            {
                int previewLen = Math.Min(rawBytes.Length, 16);
                string hexPreview = Convert.ToHexString(rawBytes.AsSpan(0, previewLen));
                await RaiseProtocolErrorAsync(
                        "HEADER_MISMATCH",
                        $"帧头校验失败：期望前缀长度 {_headerBytes.Length} 字节，实际收到 {rawBytes.Length} 字节（前 {previewLen} 字节 HEX: {hexPreview}），已丢弃该帧。")
                    .ConfigureAwait(false);
                return;
            }

            payloadSpan = payloadSpan.Slice(_headerBytes.Length);
        }

        string rawPayload = _encoding.GetString(payloadSpan);
        string barcode = rawPayload.Trim(BarcodeTrimChars);
        if (barcode.Length == 0)
        {
            return;
        }

        bool isNoRead = false;
        for (int i = 0; i < _noReadTokens.Length; i++)
        {
            if (string.Equals(barcode, _noReadTokens[i], StringComparison.OrdinalIgnoreCase))
            {
                isNoRead = true;
                break;
            }
        }

        var message = new ReaderMessage(
            DeviceId,
            ProtocolKey,
            rawPayload,
            barcode,
            isNoRead,
            rawBytes,
            DateTimeOffset.UtcNow);

        await RaiseMessageReceivedAsync(message).ConfigureAwait(false);
    }

    private ValueTask EmitFrameOverflowAsync(long observedBytes)
    {
        return RaiseProtocolErrorAsync(
            "FRAME_OVERFLOW",
            $"单帧字节数超过上限 {_maxFrameBytes} 字节（已观测 {observedBytes} 字节），已丢弃异常帧并等待帧边界恢复同步。");
    }

    private ValueTask TransitionStateAsync(ReaderConnectionState newState, string reason, bool isManualReconnect = false)
    {
        var previous = (ReaderConnectionState)Interlocked.Exchange(ref _state, (int)newState);
        if (previous == newState)
        {
            return ValueTask.CompletedTask;
        }

        var evt = new ReaderStateChangedEvent(
            DeviceId,
            previous,
            newState,
            reason,
            DateTimeOffset.UtcNow) { IsManualReconnect = isManualReconnect };

        return RaiseStateChangedAsync(evt);
    }

    private async ValueTask RaiseMessageReceivedAsync(ReaderMessage message)
    {
        var handlers = MessageReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                await handler(message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ProtocolLogMessages.ClientSubscriberException(_logger, DeviceId, nameof(MessageReceived), ex);
            }
        }
    }

    private async ValueTask RaiseStateChangedAsync(ReaderStateChangedEvent stateChangedEvent)
    {
        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                await handler(stateChangedEvent).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ProtocolLogMessages.ClientSubscriberException(_logger, DeviceId, nameof(StateChanged), ex);
            }
        }
    }

    private async ValueTask RaiseProtocolErrorAsync(string errorCode, string message)
    {
        ProtocolLogMessages.ClientProtocolError(_logger, DeviceId, errorCode, message);

        var handlers = ProtocolError;
        if (handlers is null)
        {
            return;
        }

        var evt = new ReaderProtocolErrorEvent(
            DeviceId,
            ProtocolKey,
            errorCode,
            message,
            DateTimeOffset.UtcNow);

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                await handler(evt).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ProtocolLogMessages.ClientSubscriberException(_logger, DeviceId, nameof(ProtocolError), ex);
            }
        }
    }

    private static void SafeShutdown(Socket socket)
    {
        try
        {
            if (socket.Connected)
            {
                socket.Shutdown(SocketShutdown.Both);
            }
        }
        catch
        {
            // Ignore shutdown errors on closing sockets.
        }
    }

    private readonly record struct ConnectAttemptResult(
        Socket? Socket,
        ReaderProbeStatus Status,
        string ResolvedEndpoint,
        string DiagnosticMessage,
        Exception? Exception)
    {
        public static ConnectAttemptResult Success(Socket socket, string resolvedEndpoint) =>
            new(socket, ReaderProbeStatus.Success, resolvedEndpoint, string.Empty, null);

        public static ConnectAttemptResult Failure(
            ReaderProbeStatus status,
            string resolvedEndpoint,
            string diagnosticMessage,
            Exception? exception = null) =>
            new(null, status, resolvedEndpoint, diagnosticMessage, exception);
    }

    private sealed class SilenceTimerContext(PipeReader reader, int timeoutMs)
    {
        private readonly Lock _sync = new();
        private readonly PipeReader _reader = reader;
        private readonly int _timeoutMs = timeoutMs;
        private readonly double _minElapsedMs = Math.Max(0, timeoutMs * 0.75);

        private Timer? _timer;
        private long _armedTimestamp;
        private bool _armed;
        private bool _fired;
        private bool _disposing;

        public void AttachTimer(Timer timer)
        {
            lock (_sync)
            {
                _timer = timer;
            }
        }

        public void Arm()
        {
            lock (_sync)
            {
                if (_disposing || _timer is null)
                {
                    return;
                }

                _armed = true;
                _fired = false;
                _armedTimestamp = Stopwatch.GetTimestamp();
                _timer.Change(_timeoutMs, Timeout.Infinite);
            }
        }

        public void Disarm()
        {
            lock (_sync)
            {
                _armed = false;
                if (!_disposing && _timer is not null)
                {
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
            }
        }

        public bool ConsumeFired()
        {
            lock (_sync)
            {
                bool fired = _fired;
                _fired = false;
                return fired;
            }
        }

        public void MarkDisposing()
        {
            lock (_sync)
            {
                _disposing = true;
                _armed = false;
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        public void OnTimerElapsed()
        {
            lock (_sync)
            {
                if (_disposing || !_armed)
                {
                    return;
                }

                double elapsedMs = Stopwatch.GetElapsedTime(_armedTimestamp).TotalMilliseconds;
                if (elapsedMs < _minElapsedMs && _timer is not null)
                {
                    int remainingMs = Math.Max(1, (int)Math.Ceiling(_timeoutMs - elapsedMs));
                    _timer.Change(remainingMs, Timeout.Infinite);
                    return;
                }

                _armed = false;
                _fired = true;
                _reader.CancelPendingRead();
            }
        }
    }
}

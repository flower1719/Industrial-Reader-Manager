using Microsoft.Extensions.Logging;

namespace ReaderCollector.Protocol;

internal static partial class ProtocolLogMessages
{
    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "Device {DeviceId} starting TCP reader client for {Host}:{Port} (LocalBind={LocalBindAddress})")]
    public static partial void ClientStarting(
        ILogger logger,
        string deviceId,
        string host,
        int port,
        string? localBindAddress);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "Device {DeviceId} stopped TCP reader client")]
    public static partial void ClientStopped(
        ILogger logger,
        string deviceId);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Information,
        Message = "Device {DeviceId} connected to {RemoteEndpoint} via local endpoint {LocalEndpoint}")]
    public static partial void ClientConnected(
        ILogger logger,
        string deviceId,
        string remoteEndpoint,
        string? localEndpoint);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Warning,
        Message = "Device {DeviceId} disconnected: {Reason}")]
    public static partial void ClientDisconnected(
        ILogger logger,
        string deviceId,
        string reason);

    [LoggerMessage(
        EventId = 1005,
        Level = LogLevel.Warning,
        Message = "Device {DeviceId} connect failed ({Status}): {Diagnostic}")]
    public static partial void ClientConnectFailed(
        ILogger logger,
        string deviceId,
        ReaderProbeStatus status,
        string diagnostic,
        Exception? exception);

    [LoggerMessage(
        EventId = 1006,
        Level = LogLevel.Warning,
        Message = "Device {DeviceId} scheduling reconnect in {DelayMs}ms ({Reason})")]
    public static partial void ClientReconnectScheduled(
        ILogger logger,
        string deviceId,
        int delayMs,
        string reason);

    [LoggerMessage(
        EventId = 1007,
        Level = LogLevel.Information,
        Message = "Device {DeviceId} manual reconnect requested")]
    public static partial void ClientManualReconnectTriggered(
        ILogger logger,
        string deviceId);

    [LoggerMessage(
        EventId = 1008,
        Level = LogLevel.Debug,
        Message = "Device {DeviceId} failed to apply TCP KeepAlive option")]
    public static partial void ClientKeepAliveConfigFailed(
        ILogger logger,
        string deviceId,
        Exception exception);

    [LoggerMessage(
        EventId = 1009,
        Level = LogLevel.Warning,
        Message = "Device {DeviceId} protocol error [{ErrorCode}]: {ErrorMessage}")]
    public static partial void ClientProtocolError(
        ILogger logger,
        string deviceId,
        string errorCode,
        string errorMessage);

    [LoggerMessage(
        EventId = 1010,
        Level = LogLevel.Error,
        Message = "Device {DeviceId} event subscriber threw exception in {EventName}")]
    public static partial void ClientSubscriberException(
        ILogger logger,
        string deviceId,
        string eventName,
        Exception exception);

    [LoggerMessage(
        EventId = 1011,
        Level = LogLevel.Warning,
        Message = "Device {DeviceId} failed to send command payload")]
    public static partial void ClientSendFailed(
        ILogger logger,
        string deviceId,
        Exception exception);

    [LoggerMessage(
        EventId = 1012,
        Level = LogLevel.Debug,
        Message = "Device {DeviceId} probe completed: Status={Status}, LatencyMs={LatencyMs}, Endpoint={Endpoint}")]
    public static partial void ClientProbeCompleted(
        ILogger logger,
        string deviceId,
        ReaderProbeStatus status,
        long latencyMs,
        string endpoint);
}

using Microsoft.Extensions.Logging;

namespace ReaderCollector.Host;

internal static partial class HostLogMessages
{
    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Warning,
        Message = "Ignored invalid CIDR entry '{Cidr}' in Collector:AllowedClientCidrs")]
    public static partial void InvalidCidrIgnored(ILogger logger, string cidr);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Warning,
        Message = "Client IP {ClientIp} rejected by AllowedClientCidrs policy for path {Path}")]
    public static partial void ClientIpRejected(ILogger logger, string clientIp, string path);

    [LoggerMessage(
        EventId = 3003,
        Level = LogLevel.Debug,
        Message = "Rejected unauthenticated request from {ClientIp} to {Method} {Path}")]
    public static partial void UnauthorizedApiRequest(ILogger logger, string clientIp, string method, string path);

    [LoggerMessage(
        EventId = 3010,
        Level = LogLevel.Warning,
        Message = "Static UI asset '{FileName}' was not found on disk or in embedded resources")]
    public static partial void StaticUiAssetMissing(ILogger logger, string fileName);

    [LoggerMessage(
        EventId = 3020,
        Level = LogLevel.Debug,
        Message = "SSE log stream connected from {ClientIp} (DeviceFilter={DeviceFilter})")]
    public static partial void SseClientConnected(ILogger logger, string clientIp, string deviceFilter);

    [LoggerMessage(
        EventId = 3021,
        Level = LogLevel.Debug,
        Message = "SSE log stream disconnected from {ClientIp} (DeviceFilter={DeviceFilter})")]
    public static partial void SseClientDisconnected(ILogger logger, string clientIp, string deviceFilter);

    [LoggerMessage(
        EventId = 3022,
        Level = LogLevel.Warning,
        Message = "Blocked invalid log download request from {ClientIp} (date='{Date}', name='{FileName}'): {Reason}")]
    public static partial void LogDownloadBlocked(
        ILogger logger,
        string clientIp,
        string date,
        string fileName,
        string reason);
}

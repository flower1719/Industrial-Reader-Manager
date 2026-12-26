using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Models;

public sealed record DeviceConfig
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string NetworkZone { get; init; } = "默认区域";
    public string ProtocolKey { get; init; } = ProtocolKeys.GenericTcpClient;
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 4321;
    public string LocalBindIp { get; init; } = string.Empty;
    public bool IsEnabled { get; init; } = true;
    public int ConnectTimeoutMs { get; init; } = 5000;
    public string HeaderPrefix { get; init; } = string.Empty;
    public string TailDelimiter { get; init; } = "\\r\\n";
    public string EncodingName { get; init; } = "ASCII";
    public string NoReadTokens { get; init; } = "NoRead";
    public bool IgnoreNoRead { get; init; }
    public int FrameTimeoutMs { get; init; } = 50;
    public int DedupWindowMs { get; init; }
    public int DedupWindowSeconds { get; init; } = -1;
    public string MainEqpId { get; init; } = string.Empty;
    public string MainEqpName { get; init; } = string.Empty;
    public string DefaultLotId { get; init; } = string.Empty;
    public string SliceType { get; init; } = string.Empty;
    public string TraceType { get; init; } = "TrackIn";
    public int KeepAliveTimeMs { get; init; } = 15000;
    public int KeepAliveIntervalMs { get; init; } = 5000;
    public int MaxReconnectDelayMs { get; init; } = 10000;
    public string Remark { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public DeviceProtocolOptions ToProtocolOptions() => new()
    {
        DeviceId = DeviceId,
        ProtocolKey = string.IsNullOrWhiteSpace(ProtocolKey) ? ProtocolKeys.GenericTcpClient : ProtocolKey,
        Host = Host,
        Port = Port,
        LocalBindAddress = string.IsNullOrWhiteSpace(LocalBindIp) ? null : LocalBindIp.Trim(),
        ConnectTimeoutMs = ConnectTimeoutMs > 0 ? ConnectTimeoutMs : 5000,
        HeaderPrefix = HeaderPrefix ?? string.Empty,
        TailDelimiter = TailDelimiter ?? string.Empty,
        EncodingName = string.IsNullOrWhiteSpace(EncodingName) ? "ASCII" : EncodingName,
        NoReadTokens = NoReadTokens ?? string.Empty,
        FrameTimeoutMs = FrameTimeoutMs > 0 ? FrameTimeoutMs : 50,
        KeepAliveTimeMs = KeepAliveTimeMs > 0 ? KeepAliveTimeMs : 15000,
        KeepAliveIntervalMs = KeepAliveIntervalMs > 0 ? KeepAliveIntervalMs : 5000,
        MaxReconnectDelayMs = MaxReconnectDelayMs > 0 ? MaxReconnectDelayMs : 10000
    };
}

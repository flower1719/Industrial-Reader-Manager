using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Models;

public sealed record DeviceUpsertModel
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
}

public sealed record DeviceImportResult(
    int Imported,
    int Updated,
    int Failed,
    IReadOnlyList<string> Errors);

public sealed record BatchProbeItem(
    string DeviceId,
    string DeviceName,
    string NetworkZone,
    string Host,
    int Port,
    string LocalBindIp,
    ReaderProbeResult Result);

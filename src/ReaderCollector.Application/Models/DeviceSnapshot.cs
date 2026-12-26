using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Models;

// Observed times belong to a device entry, never to its exportable settings.
public readonly record struct DeviceConnectionTimes(
    DateTimeOffset? FirstConnectedAt,
    DateTimeOffset? LastConnectedAt,
    DateTimeOffset? LastDisconnectedAt);

public sealed record DeviceSnapshot
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string NetworkZone { get; init; } = "默认区域";
    public string ProtocolKey { get; init; } = ProtocolKeys.GenericTcpClient;
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 4321;
    public string LocalBindIp { get; init; } = string.Empty;
    public bool IsEnabled { get; init; }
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

    public ReaderConnectionState State { get; init; }
    public string StateReason { get; init; } = string.Empty;
    public DateTimeOffset? FirstConnectedAt { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
    public DateTimeOffset? LastDisconnectedAt { get; init; }
    public string? LastBarcode { get; init; }
    public bool LastBarcodeIsNoRead { get; init; }
    public DateTimeOffset? LastReceivedAt { get; init; }
    public long TodayOkCount { get; init; }
    public long TodayNoReadCount { get; init; }
    public long TodayDuplicateCount { get; init; }
    public long TodayErrorCount { get; init; }
    public double ReadRatePercent { get; init; }

    public static DeviceSnapshot Create(
        DeviceConfig config,
        ReaderConnectionState state,
        string stateReason,
        string? lastBarcode,
        bool lastBarcodeIsNoRead,
        DateTimeOffset? lastReceivedAt,
        long todayOkCount,
        long todayNoReadCount,
        long todayDuplicateCount,
        long todayErrorCount,
        DeviceConnectionTimes connectionTimes = default)
    {
        var total = todayOkCount + todayNoReadCount;
        var readRate = total > 0 ? Math.Round(todayOkCount * 100.0 / total, 2) : 0.0;

        return new DeviceSnapshot
        {
            DeviceId = config.DeviceId,
            DeviceName = config.DeviceName,
            NetworkZone = config.NetworkZone,
            ProtocolKey = config.ProtocolKey,
            Host = config.Host,
            Port = config.Port,
            LocalBindIp = config.LocalBindIp,
            IsEnabled = config.IsEnabled,
            ConnectTimeoutMs = config.ConnectTimeoutMs,
            HeaderPrefix = config.HeaderPrefix,
            TailDelimiter = config.TailDelimiter,
            EncodingName = config.EncodingName,
            NoReadTokens = config.NoReadTokens,
            IgnoreNoRead = config.IgnoreNoRead,
            FrameTimeoutMs = config.FrameTimeoutMs,
            DedupWindowMs = config.DedupWindowMs,
            DedupWindowSeconds = config.DedupWindowSeconds,
            MainEqpId = config.MainEqpId,
            MainEqpName = config.MainEqpName,
            DefaultLotId = config.DefaultLotId,
            SliceType = config.SliceType,
            TraceType = config.TraceType,
            KeepAliveTimeMs = config.KeepAliveTimeMs,
            KeepAliveIntervalMs = config.KeepAliveIntervalMs,
            MaxReconnectDelayMs = config.MaxReconnectDelayMs,
            Remark = config.Remark,
            CreatedAt = config.CreatedAt,
            UpdatedAt = config.UpdatedAt,
            State = state,
            StateReason = stateReason,
            FirstConnectedAt = connectionTimes.FirstConnectedAt,
            LastConnectedAt = connectionTimes.LastConnectedAt,
            LastDisconnectedAt = connectionTimes.LastDisconnectedAt,
            LastBarcode = lastBarcode,
            LastBarcodeIsNoRead = lastBarcodeIsNoRead,
            LastReceivedAt = lastReceivedAt,
            TodayOkCount = todayOkCount,
            TodayNoReadCount = todayNoReadCount,
            TodayDuplicateCount = todayDuplicateCount,
            TodayErrorCount = todayErrorCount,
            ReadRatePercent = readRate
        };
    }
}

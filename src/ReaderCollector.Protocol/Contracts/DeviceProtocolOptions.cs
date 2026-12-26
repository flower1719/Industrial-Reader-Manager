namespace ReaderCollector.Protocol;

public static class ProtocolKeys
{
    public const string GenericTcpClient = "Generic.TcpClient";
}

public sealed record DeviceProtocolOptions
{
    public required string DeviceId { get; init; }
    public string ProtocolKey { get; init; } = ProtocolKeys.GenericTcpClient;
    public required string Host { get; init; }
    public int Port { get; init; } = 4321;
    public string? LocalBindAddress { get; init; }
    public int ConnectTimeoutMs { get; init; } = 5000;
    public string HeaderPrefix { get; init; } = string.Empty;
    public string TailDelimiter { get; init; } = "\\r\\n";
    public string EncodingName { get; init; } = "ASCII";
    public string NoReadTokens { get; init; } = "NoRead";
    public int FrameTimeoutMs { get; init; } = 50;
    public int KeepAliveTimeMs { get; init; } = 15000;
    public int KeepAliveIntervalMs { get; init; } = 5000;
    public int KeepAliveRetryCount { get; init; } = 3;
    public int MaxReconnectDelayMs { get; init; } = 10000;
    public int MaxFrameBytes { get; init; } = 4096;
}

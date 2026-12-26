namespace ReaderCollector.Protocol;

public sealed record ReaderProtocolErrorEvent(
    string DeviceId,
    string ProtocolKey,
    string ErrorCode,
    string Message,
    DateTimeOffset OccurredAt);

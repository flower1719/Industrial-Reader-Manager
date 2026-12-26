namespace ReaderCollector.Protocol;

public sealed record ReaderMessage(
    string DeviceId,
    string ProtocolKey,
    string RawPayload,
    string Barcode,
    bool IsNoRead,
    byte[]? RawBytes,
    DateTimeOffset ReceivedAt);

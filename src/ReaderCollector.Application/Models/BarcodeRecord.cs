namespace ReaderCollector.Application.Models;

public sealed record BarcodeRecord
{
    public long Id { get; init; }
    public string EventUuid { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public string NetworkZone { get; init; } = string.Empty;
    public string Barcode { get; init; } = string.Empty;
    public string RawPayload { get; init; } = string.Empty;
    public bool IsNoRead { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}

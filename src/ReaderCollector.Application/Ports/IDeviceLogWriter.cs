namespace ReaderCollector.Application.Ports;

public sealed record DeviceLogWriteEntry(
    string DeviceId,
    string Level,
    string Category,
    string Message,
    DateTimeOffset OccurredAt,
    string? RawHex = null);

public interface IDeviceLogWriter
{
    long DroppedCount => 0;
    ValueTask WriteAsync(DeviceLogWriteEntry entry, CancellationToken ct = default);
    Task FlushAsync(CancellationToken ct = default);
    void PurgeOldDirectories(int retentionDays);
}

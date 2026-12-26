namespace ReaderCollector.Application.Models;

public sealed record DeviceDailyStats(
    string DeviceId,
    long OkCount,
    long NoReadCount,
    string? LastBarcode,
    bool LastBarcodeIsNoRead,
    DateTimeOffset? LastReceivedAt);

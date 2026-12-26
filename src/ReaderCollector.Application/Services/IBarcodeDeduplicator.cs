using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;

namespace ReaderCollector.Application.Services;

public interface IBarcodeDeduplicator
{
    int Count { get; }
    int MaxEntries { get; }

    bool TryAccept(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt,
        TimeSpan window);

    TimeSpan ResolveEffectiveWindow(DeviceConfig? config, CollectorOptions options);

    int PurgeExpired(DateTimeOffset now, TimeSpan maxRetention);
}

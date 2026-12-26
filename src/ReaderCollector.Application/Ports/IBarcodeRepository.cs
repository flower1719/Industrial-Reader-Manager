using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface IBarcodeRepository
{
    Task<int> InsertBatchAsync(IReadOnlyList<BarcodeRecord> records, CancellationToken ct = default);
    Task<int> InsertBatchIdempotentAsync(IReadOnlyList<BarcodeRecord> records, CancellationToken ct = default);
    Task<PagedResult<BarcodeRecord>> QueryAsync(BarcodeQueryFilter filter, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, DeviceDailyStats>> GetTodayStatsAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toExclusive,
        CancellationToken ct = default);
    Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
}

using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface IEventLogRepository
{
    Task InsertAsync(DeviceEventRecord record, CancellationToken ct = default);
    Task<int> InsertBatchAsync(IReadOnlyList<DeviceEventRecord> records, CancellationToken ct = default);
    Task<PagedResult<DeviceEventRecord>> QueryAsync(EventLogQueryFilter filter, CancellationToken ct = default);
    Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
}

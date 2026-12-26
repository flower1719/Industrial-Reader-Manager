using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface IDeviceRepository
{
    Task<IReadOnlyList<DeviceConfig>> GetAllAsync(CancellationToken ct = default);
    Task<DeviceConfig?> GetByIdAsync(string deviceId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, DeviceConnectionTimes>> GetConnectionTimesAsync(
        string? deviceId = null, CancellationToken ct = default);
    Task SaveConnectionTimesAsync(
        string deviceId, DateTimeOffset createdAt, DeviceConnectionTimes times, CancellationToken ct = default);
    Task<bool> ExistsAsync(string deviceId, CancellationToken ct = default);
    Task InsertAsync(DeviceConfig device, CancellationToken ct = default);
    Task UpdateAsync(DeviceConfig device, CancellationToken ct = default);
    Task<bool> DeleteAsync(string deviceId, CancellationToken ct = default);
    Task UpsertManyAsync(IReadOnlyList<DeviceConfig> devices, CancellationToken ct = default);
}

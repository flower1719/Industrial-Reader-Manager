using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface IConfigSnapshotStore
{
    Task SaveDevicesSnapshotAsync(IReadOnlyList<DeviceConfig> devices, CancellationToken ct = default);
}

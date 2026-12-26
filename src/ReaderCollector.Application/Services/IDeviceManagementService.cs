using ReaderCollector.Application.Models;
using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Services;

public sealed class DeviceValidationException : Exception
{
    public DeviceValidationException(string message) : base(message)
    {
    }
}

public sealed class DeviceConflictException : Exception
{
    public DeviceConflictException(string message) : base(message)
    {
    }
}

public sealed class DeviceNotFoundException : Exception
{
    public DeviceNotFoundException(string deviceId)
        : base($"Device '{deviceId}' was not found.")
    {
        DeviceId = deviceId;
    }

    public string DeviceId { get; }
}

public interface IDeviceManagementService
{
    Task<IReadOnlyList<DeviceSnapshot>> GetAllSnapshotsAsync(
        string? networkZone = null,
        ReaderConnectionState? state = null,
        CancellationToken ct = default);

    Task<DeviceSnapshot?> GetSnapshotAsync(string deviceId, CancellationToken ct = default);
    Task<DeviceConfig?> GetConfigAsync(string deviceId, CancellationToken ct = default);

    Task<DeviceSnapshot> CreateDeviceAsync(
        DeviceUpsertModel model,
        string operatorIp = "system",
        CancellationToken ct = default);

    Task<DeviceSnapshot> UpdateDeviceAsync(
        string deviceId,
        DeviceUpsertModel model,
        string operatorIp = "system",
        CancellationToken ct = default);

    Task<bool> DeleteDeviceAsync(
        string deviceId,
        string operatorIp = "system",
        CancellationToken ct = default);

    Task<DeviceSnapshot> SetEnabledAsync(
        string deviceId,
        bool enabled,
        string operatorIp = "system",
        CancellationToken ct = default);

    Task<bool> ReconnectDeviceAsync(
        string deviceId,
        string operatorIp = "system",
        CancellationToken ct = default);

    Task<ReaderProbeResult> ProbeDeviceAsync(string deviceId, CancellationToken ct = default);

    Task<IReadOnlyList<BatchProbeItem>> ProbeBatchAsync(
        string? networkZone = null,
        IReadOnlyList<string>? deviceIds = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<DeviceConfig>> ExportDevicesAsync(CancellationToken ct = default);

    Task<DeviceImportResult> ImportDevicesAsync(
        IReadOnlyList<DeviceUpsertModel> devices,
        bool overwriteExisting = false,
        string operatorIp = "system",
        CancellationToken ct = default);

    string GetDeviceNetworkZone(string deviceId);

    bool TryCheckDuplicate(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt,
        out string networkZone);

    void RecordDeviceProcessedBarcode(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt);

    void RecordDeviceError(string deviceId);
}

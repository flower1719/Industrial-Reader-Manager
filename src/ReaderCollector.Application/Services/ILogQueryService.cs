using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Services;

public interface ILogQueryService
{
    Task<PagedResult<BarcodeRecord>> QueryBarcodesAsync(
        BarcodeQueryFilter filter,
        CancellationToken ct = default);

    Task<PagedResult<DeviceEventRecord>> QueryEventsAsync(
        EventLogQueryFilter filter,
        CancellationToken ct = default);

    Task<IReadOnlyList<LogFileEntry>> ListLogFilesAsync(
        string? deviceId = null,
        CancellationToken ct = default);

    string ResolveDownloadFilePath(string date, string fileName);

    Task RecordAuditAsync(
        string message,
        string level = EventLogLevels.Info,
        string deviceId = "SYSTEM",
        string category = EventLogCategories.Audit,
        CancellationToken ct = default);
}

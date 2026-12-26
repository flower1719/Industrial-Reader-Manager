using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class LogQueryService : ILogQueryService
{
    private readonly IBarcodeRepository _barcodeRepository;
    private readonly IEventLogRepository _eventLogRepository;
    private readonly IDeviceLogFileStore _logFileStore;
    private readonly IDeviceLogWriter _deviceLogWriter;
    private readonly IRealtimeLogBroadcaster _broadcaster;
    private readonly ILogger<LogQueryService> _logger;

    public LogQueryService(
        IBarcodeRepository barcodeRepository,
        IEventLogRepository eventLogRepository,
        IDeviceLogFileStore logFileStore,
        IDeviceLogWriter deviceLogWriter,
        IRealtimeLogBroadcaster broadcaster,
        ILogger<LogQueryService> logger)
    {
        _barcodeRepository = barcodeRepository ?? throw new ArgumentNullException(nameof(barcodeRepository));
        _eventLogRepository = eventLogRepository ?? throw new ArgumentNullException(nameof(eventLogRepository));
        _logFileStore = logFileStore ?? throw new ArgumentNullException(nameof(logFileStore));
        _deviceLogWriter = deviceLogWriter ?? throw new ArgumentNullException(nameof(deviceLogWriter));
        _broadcaster = broadcaster ?? throw new ArgumentNullException(nameof(broadcaster));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<PagedResult<BarcodeRecord>> QueryBarcodesAsync(
        BarcodeQueryFilter filter,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _barcodeRepository.QueryAsync(filter, ct);
    }

    public Task<PagedResult<DeviceEventRecord>> QueryEventsAsync(
        EventLogQueryFilter filter,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _eventLogRepository.QueryAsync(filter, ct);
    }

    public Task<IReadOnlyList<LogFileEntry>> ListLogFilesAsync(
        string? deviceId = null,
        CancellationToken ct = default) =>
        _logFileStore.ListFilesAsync(deviceId, ct);

    public string ResolveDownloadFilePath(string date, string fileName) =>
        _logFileStore.ResolveSafeFilePath(date, fileName);

    public async Task RecordAuditAsync(
        string message,
        string level = EventLogLevels.Info,
        string deviceId = "SYSTEM",
        string category = EventLogCategories.Audit,
        CancellationToken ct = default)
    {
        var occurredAt = DateTimeOffset.UtcNow;
        var normalizedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? "SYSTEM" : deviceId.Trim();
        var normalizedLevel = string.IsNullOrWhiteSpace(level) ? EventLogLevels.Info : level.Trim().ToUpperInvariant();
        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? EventLogCategories.Audit : category.Trim().ToUpperInvariant();
        var safeMessage = message ?? string.Empty;

        var record = new DeviceEventRecord
        {
            DeviceId = normalizedDeviceId,
            NetworkZone = string.Empty,
            Level = normalizedLevel,
            Category = normalizedCategory,
            Message = safeMessage,
            OccurredAt = occurredAt
        };

        try
        {
            await _eventLogRepository.InsertAsync(record, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.AuditDbInsertFailed(_logger, normalizedDeviceId, normalizedCategory, ex);
        }

        try
        {
            await _deviceLogWriter.WriteAsync(
                new DeviceLogWriteEntry(
                    normalizedDeviceId,
                    normalizedLevel,
                    normalizedCategory,
                    safeMessage,
                    occurredAt),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Local file log write error must never break caller business flow.
        }

        _broadcaster.Publish(new RealtimeLogEvent
        {
            Kind = RealtimeLogKinds.Event,
            DeviceId = normalizedDeviceId,
            NetworkZone = string.Empty,
            Level = normalizedLevel,
            Category = normalizedCategory,
            Message = safeMessage,
            OccurredAt = occurredAt
        });
    }
}

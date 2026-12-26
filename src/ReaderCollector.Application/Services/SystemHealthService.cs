using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Services;

public sealed class SystemHealthService : ISystemHealthService
{
    private const double BytesPerMb = 1024.0 * 1024.0;

    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly IDatabaseHealthProbe _dbHealthProbe;
    private readonly IDiskSpaceMonitor _diskSpaceMonitor;
    private readonly IFallbackSpoolStore _fallbackSpoolStore;
    private readonly IDeviceManagementService _deviceManagementService;
    private readonly IExternalTraceSink? _externalTraceSink;
    private readonly ISqlServerFallbackSpoolStore? _sqlServerSpoolStore;
    private readonly IBarcodeDeduplicator? _deduplicator;
    private readonly IDeviceLogWriter? _deviceLogWriter;
    private readonly IRealtimeLogBroadcaster? _broadcaster;
    private readonly IRuntimeDatabaseConfigService? _runtimeConfigService;

    public SystemHealthService(
        IDatabaseHealthProbe dbHealthProbe,
        IDiskSpaceMonitor diskSpaceMonitor,
        IFallbackSpoolStore fallbackSpoolStore,
        IDeviceManagementService deviceManagementService,
        IExternalTraceSink? externalTraceSink = null,
        ISqlServerFallbackSpoolStore? sqlServerSpoolStore = null,
        IBarcodeDeduplicator? deduplicator = null,
        IDeviceLogWriter? deviceLogWriter = null,
        IRealtimeLogBroadcaster? broadcaster = null,
        IRuntimeDatabaseConfigService? runtimeConfigService = null)
    {
        _dbHealthProbe = dbHealthProbe ?? throw new ArgumentNullException(nameof(dbHealthProbe));
        _diskSpaceMonitor = diskSpaceMonitor ?? throw new ArgumentNullException(nameof(diskSpaceMonitor));
        _fallbackSpoolStore = fallbackSpoolStore ?? throw new ArgumentNullException(nameof(fallbackSpoolStore));
        _deviceManagementService = deviceManagementService ?? throw new ArgumentNullException(nameof(deviceManagementService));
        _externalTraceSink = externalTraceSink;
        _sqlServerSpoolStore = sqlServerSpoolStore;
        _deduplicator = deduplicator;
        _deviceLogWriter = deviceLogWriter;
        _broadcaster = broadcaster;
        _runtimeConfigService = runtimeConfigService;
    }

    public async Task<SystemHealthSnapshot> GetHealthAsync(CancellationToken ct = default)
    {
        var uptimeSeconds = Math.Max(0L, (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds);

        bool dbHealthy;
        string dbMessage;
        try
        {
            (dbHealthy, dbMessage) = await _dbHealthProbe.CheckWritableAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            dbHealthy = false;
            dbMessage = ex.Message;
        }

        var disk = _diskSpaceMonitor.CheckDiskSpace();

        long pendingFallback;
        try
        {
            pendingFallback = await _fallbackSpoolStore.GetPendingRecordCountAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pendingFallback = -1;
            dbMessage = string.IsNullOrWhiteSpace(dbMessage) ? ex.Message : dbMessage;
        }

        var sqlServerEnabled = (_runtimeConfigService is null || _runtimeConfigService.Current.SqlServerEnabled) &&
            _externalTraceSink is { IsEnabled: true };
        var sqlServerHealthy = true;
        var sqlServerMessage = "未启用";
        long sqlServerPendingFallback = 0;

        if (sqlServerEnabled)
        {
            try
            {
                (sqlServerHealthy, sqlServerMessage) = await _externalTraceSink!
                    .CheckHealthAsync(ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sqlServerHealthy = false;
                sqlServerMessage = ex.Message;
            }
        }

        // Local records queued before a hot disable still need to be replayed.
        if (_sqlServerSpoolStore is not null)
        {
            try
            {
                sqlServerPendingFallback = await _sqlServerSpoolStore
                    .GetPendingRecordCountAsync(ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sqlServerPendingFallback = -1;
                sqlServerMessage = $"{sqlServerMessage}，无法读取本地 SQL Server 待补传记录数";
            }
        }

        var snapshots = await _deviceManagementService.GetAllSnapshotsAsync(ct: ct).ConfigureAwait(false);
        var totalDevices = snapshots.Count;
        var onlineDevices = 0;
        var faultedDevices = 0;

        for (var i = 0; i < snapshots.Count; i++)
        {
            var state = snapshots[i].State;
            if (state == ReaderConnectionState.Connected)
            {
                onlineDevices++;
            }
            else if (state == ReaderConnectionState.Faulted)
            {
                faultedDevices++;
            }
        }

        var localHealthy = dbHealthy && !disk.IsLow && pendingFallback == 0;
        var externalHealthy = sqlServerHealthy && sqlServerPendingFallback == 0;
        var status = localHealthy && externalHealthy ? "Healthy" : "Degraded";

        var workingSetMb = Math.Round(Environment.WorkingSet / BytesPerMb, 2);
        var managedHeapMb = Math.Round(GC.GetTotalMemory(forceFullCollection: false) / BytesPerMb, 2);
        var dedupCacheCount = _deduplicator?.Count ?? 0;
        var dedupCacheCapacity = _deduplicator?.MaxEntries ?? 0;
        var droppedLogCount = _deviceLogWriter?.DroppedCount ?? 0;
        var activeSseClients = _broadcaster?.ActiveSubscriberCount ?? 0;

        return new SystemHealthSnapshot(
            status,
            _startedAt,
            uptimeSeconds,
            dbHealthy,
            dbMessage,
            Math.Round(disk.FreeMb, 2),
            disk.IsLow,
            pendingFallback,
            totalDevices,
            onlineDevices,
            faultedDevices,
            sqlServerEnabled,
            sqlServerHealthy,
            sqlServerMessage,
            sqlServerPendingFallback,
            workingSetMb,
            managedHeapMb,
            dedupCacheCount,
            dedupCacheCapacity,
            droppedLogCount,
            activeSseClients);
    }
}

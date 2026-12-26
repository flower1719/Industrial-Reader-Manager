using Microsoft.Extensions.Logging;

namespace ReaderCollector.Application;

internal static partial class ApplicationLogMessages
{
    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Information,
        Message = "Bootstrapping SQLite database and authentication configuration")]
    public static partial void DatabaseBootstrapStarting(ILogger logger);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Information,
        Message = "Database and authentication bootstrap completed")]
    public static partial void DatabaseBootstrapCompleted(ILogger logger);

    [LoggerMessage(
        EventId = 2010,
        Level = LogLevel.Information,
        Message = "Access key initialized from configuration (plaintext value redacted)")]
    public static partial void AuthKeyInitializedFromConfig(ILogger logger);

    [LoggerMessage(
        EventId = 2011,
        Level = LogLevel.Warning,
        Message = "Configured InitialAccessKey was ignored because its length is below the minimum requirement ({MinLength})")]
    public static partial void AuthConfigKeyTooShort(ILogger logger, int minLength);

    [LoggerMessage(
        EventId = 2012,
        Level = LogLevel.Information,
        Message = "Access key initialized by client {ClientIp}")]
    public static partial void AuthKeyInitializedByClient(ILogger logger, string clientIp);

    [LoggerMessage(
        EventId = 2013,
        Level = LogLevel.Information,
        Message = "Client {ClientIp} authenticated successfully")]
    public static partial void AuthLoginSucceeded(ILogger logger, string clientIp);

    [LoggerMessage(
        EventId = 2014,
        Level = LogLevel.Warning,
        Message = "Client {ClientIp} authentication failed (consecutive failures: {FailureCount}/{MaxFailures})")]
    public static partial void AuthLoginFailed(ILogger logger, string clientIp, int failureCount, int maxFailures);

    [LoggerMessage(
        EventId = 2015,
        Level = LogLevel.Warning,
        Message = "Client {ClientIp} temporarily locked for {LockoutSeconds}s after {FailureCount} consecutive failed attempts")]
    public static partial void AuthClientLocked(ILogger logger, string clientIp, int lockoutSeconds, int failureCount);

    [LoggerMessage(
        EventId = 2016,
        Level = LogLevel.Information,
        Message = "Client {ClientIp} changed the system access key")]
    public static partial void AuthKeyChanged(ILogger logger, string clientIp);

    [LoggerMessage(
        EventId = 2017,
        Level = LogLevel.Information,
        Message = "Client {ClientIp} logged out")]
    public static partial void AuthLogout(ILogger logger, string clientIp);

    [LoggerMessage(
        EventId = 2020,
        Level = LogLevel.Debug,
        Message = "Realtime log subscriber {SubscriberId} connected (DeviceFilter={DeviceFilter})")]
    public static partial void RealtimeSubscriberConnected(ILogger logger, Guid subscriberId, string deviceFilter);

    [LoggerMessage(
        EventId = 2021,
        Level = LogLevel.Debug,
        Message = "Realtime log subscriber {SubscriberId} disconnected")]
    public static partial void RealtimeSubscriberDisconnected(ILogger logger, Guid subscriberId);

    [LoggerMessage(
        EventId = 2025,
        Level = LogLevel.Warning,
        Message = "Failed to persist audit event to database for {DeviceId} [{Category}]; continuing with local log and SSE")]
    public static partial void AuditDbInsertFailed(ILogger logger, string deviceId, string category, Exception exception);

    [LoggerMessage(
        EventId = 2030,
        Level = LogLevel.Information,
        Message = "Barcode ingestion pipeline started (Capacity={Capacity}, BatchSize={BatchSize}, FlushIntervalMs={FlushIntervalMs})")]
    public static partial void PipelineStarted(ILogger logger, int capacity, int batchSize, int flushIntervalMs);

    [LoggerMessage(
        EventId = 2031,
        Level = LogLevel.Information,
        Message = "Barcode ingestion pipeline completed and drained all in-flight records")]
    public static partial void PipelineDrained(ILogger logger);

    [LoggerMessage(
        EventId = 2032,
        Level = LogLevel.Warning,
        Message = "Barcode ingestion pipeline drain timed out after {TimeoutMs:F0}ms")]
    public static partial void PipelineDrainTimeout(ILogger logger, double timeoutMs);

    [LoggerMessage(
        EventId = 2033,
        Level = LogLevel.Warning,
        Message = "Dropping barcode message for {DeviceId} because ingestion pipeline is already closed")]
    public static partial void PipelineEnqueueAfterClose(ILogger logger, string deviceId);

    [LoggerMessage(
        EventId = 2034,
        Level = LogLevel.Error,
        Message = "Database batch insert failed for {BatchCount} barcode record(s); spilling to local fallback store")]
    public static partial void PipelineDatabaseInsertFailed(ILogger logger, int batchCount, Exception exception);

    [LoggerMessage(
        EventId = 2035,
        Level = LogLevel.Critical,
        Message = "Local fallback spool write also failed for {BatchCount} barcode record(s)")]
    public static partial void PipelineFallbackSpoolFailed(ILogger logger, int batchCount, Exception exception);

    [LoggerMessage(
        EventId = 2036,
        Level = LogLevel.Error,
        Message = "Failed to process barcode pipeline item for device {DeviceId}")]
    public static partial void PipelineItemProcessingFailed(ILogger logger, string deviceId, Exception exception);

    [LoggerMessage(
        EventId = 2037,
        Level = LogLevel.Error,
        Message = "Unexpected fatal error in barcode ingestion pipeline consumer loop")]
    public static partial void PipelineFatalError(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2040,
        Level = LogLevel.Information,
        Message = "Device session manager starting {EnabledCount} enabled device(s) out of {TotalCount} configured")]
    public static partial void SessionManagerStarting(ILogger logger, int enabledCount, int totalCount);

    [LoggerMessage(
        EventId = 2041,
        Level = LogLevel.Information,
        Message = "Device session manager stopping {DeviceCount} device context(s) and draining ingestion pipeline")]
    public static partial void SessionManagerStopping(ILogger logger, int deviceCount);

    [LoggerMessage(
        EventId = 2042,
        Level = LogLevel.Warning,
        Message = "Failed to load today's barcode statistics during startup; continuing with zeroed counters")]
    public static partial void TodayStatsLoadFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2043,
        Level = LogLevel.Error,
        Message = "Device {DeviceId} failed to start client session")]
    public static partial void DeviceStartFailed(ILogger logger, string deviceId, Exception exception);

    [LoggerMessage(
        EventId = 2044,
        Level = LogLevel.Warning,
        Message = "Device {DeviceId} encountered an error while stopping or disposing client")]
    public static partial void DeviceStopFailed(ILogger logger, string deviceId, Exception exception);

    [LoggerMessage(
        EventId = 2045,
        Level = LogLevel.Warning,
        Message = "Failed to save atomic device configuration backup snapshot")]
    public static partial void ConfigSnapshotSaveFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2046,
        Level = LogLevel.Error,
        Message = "Unhandled exception inside device {DeviceId} client callback {CallbackName}")]
    public static partial void ClientCallbackFailed(ILogger logger, string deviceId, string callbackName, Exception exception);

    [LoggerMessage(
        EventId = 2047,
        Level = LogLevel.Warning,
        Message = "Failed to persist device {DeviceId} event [{Category}] to database")]
    public static partial void DeviceEventDbInsertFailed(ILogger logger, string deviceId, string category, Exception exception);

    [LoggerMessage(
        EventId = 2050,
        Level = LogLevel.Information,
        Message = "Fallback compensation worker started (ScanIntervalSeconds={IntervalSeconds})")]
    public static partial void FallbackWorkerStarted(ILogger logger, int intervalSeconds);

    [LoggerMessage(
        EventId = 2051,
        Level = LogLevel.Warning,
        Message = "Database not writable ({Reason}); deferring replay of {PendingFileCount} fallback spool file(s)")]
    public static partial void FallbackDbUnhealthy(ILogger logger, int pendingFileCount, string reason);

    [LoggerMessage(
        EventId = 2052,
        Level = LogLevel.Information,
        Message = "Replayed fallback file {FileName}: {TotalCount} record(s) processed, {InsertedCount} newly inserted")]
    public static partial void FallbackFileRecovered(ILogger logger, string fileName, int totalCount, int insertedCount);

    [LoggerMessage(
        EventId = 2053,
        Level = LogLevel.Warning,
        Message = "Fallback replay interrupted on {FileName} at offset {Offset}/{TotalCount}; rewriting remaining records")]
    public static partial void FallbackReplayFailed(ILogger logger, string fileName, int offset, int totalCount, Exception exception);

    [LoggerMessage(
        EventId = 2054,
        Level = LogLevel.Error,
        Message = "Failed to rewrite remaining fallback records for {FileName}")]
    public static partial void FallbackRewriteFailed(ILogger logger, string fileName, Exception exception);

    [LoggerMessage(
        EventId = 2055,
        Level = LogLevel.Error,
        Message = "Unexpected error during fallback compensation cycle")]
    public static partial void FallbackCycleFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2060,
        Level = LogLevel.Debug,
        Message = "Purged {PurgedCount} expired authentication session(s)")]
    public static partial void ExpiredSessionsPurged(ILogger logger, int purgedCount);

    [LoggerMessage(
        EventId = 2061,
        Level = LogLevel.Information,
        Message = "Retention cleanup completed: purged {DeletedBarcodes} barcode(s) and {DeletedEvents} event(s) older than {DbRetentionDays}d; log retention={LogRetentionDays}d")]
    public static partial void RetentionCleanupCompleted(
        ILogger logger,
        int deletedBarcodes,
        int deletedEvents,
        int dbRetentionDays,
        int logRetentionDays);

    [LoggerMessage(
        EventId = 2062,
        Level = LogLevel.Warning,
        Message = "Retention maintenance cycle encountered an error")]
    public static partial void RetentionCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2063,
        Level = LogLevel.Debug,
        Message = "Purged {PurgedCount} expired deduplication cache entry/entries")]
    public static partial void ExpiredDedupEntriesPurged(ILogger logger, int purgedCount);

    [LoggerMessage(
        EventId = 2070,
        Level = LogLevel.Information,
        Message = "SQL Server external trace sink schema check succeeded")]
    public static partial void SqlServerSchemaEnsured(ILogger logger);

    [LoggerMessage(
        EventId = 2071,
        Level = LogLevel.Warning,
        Message = "SQL Server external trace sink schema check failed at startup; continuing with local SQLite and SQL Server fallback spool")]
    public static partial void SqlServerSchemaBootstrapFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2072,
        Level = LogLevel.Information,
        Message = "SQL Server batch dispatcher started (Capacity={Capacity}, BatchSize={BatchSize}, FlushIntervalMs={FlushIntervalMs})")]
    public static partial void SqlServerDispatcherStarted(ILogger logger, int capacity, int batchSize, int flushIntervalMs);

    [LoggerMessage(
        EventId = 2073,
        Level = LogLevel.Information,
        Message = "SQL Server batch dispatcher completed and drained all in-flight records")]
    public static partial void SqlServerDispatcherDrained(ILogger logger);

    [LoggerMessage(
        EventId = 2074,
        Level = LogLevel.Warning,
        Message = "SQL Server batch dispatcher drain timed out after {TimeoutMs:F0}ms")]
    public static partial void SqlServerDispatcherDrainTimeout(ILogger logger, double timeoutMs);

    [LoggerMessage(
        EventId = 2075,
        Level = LogLevel.Warning,
        Message = "Dropping SQL Server trace record for {DeviceId} because dispatcher channel is already closed")]
    public static partial void SqlServerDispatcherEnqueueAfterClose(ILogger logger, string deviceId);

    [LoggerMessage(
        EventId = 2076,
        Level = LogLevel.Debug,
        Message = "SQL Server batch inserted: Attempted={Attempted}, Inserted={Inserted}, Deduplicated={Deduplicated}, IntraBatchDropped={IntraBatchDropped}")]
    public static partial void SqlServerBatchDispatched(
        ILogger logger,
        int attempted,
        int inserted,
        int deduplicated,
        int intraBatchDropped);

    [LoggerMessage(
        EventId = 2077,
        Level = LogLevel.Error,
        Message = "SQL Server batch insert failed for {BatchCount} trace record(s); spilling to SQL Server fallback store")]
    public static partial void SqlServerBatchInsertFailed(ILogger logger, int batchCount, Exception exception);

    [LoggerMessage(
        EventId = 2078,
        Level = LogLevel.Critical,
        Message = "SQL Server fallback spool write also failed for {BatchCount} trace record(s)")]
    public static partial void SqlServerFallbackSpoolFailed(ILogger logger, int batchCount, Exception exception);

    [LoggerMessage(
        EventId = 2079,
        Level = LogLevel.Error,
        Message = "Unexpected fatal error in SQL Server batch dispatcher consumer loop")]
    public static partial void SqlServerDispatcherFatalError(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2080,
        Level = LogLevel.Information,
        Message = "SQL Server fallback compensation worker started (ScanIntervalSeconds={IntervalSeconds})")]
    public static partial void SqlServerFallbackWorkerStarted(ILogger logger, int intervalSeconds);

    [LoggerMessage(
        EventId = 2081,
        Level = LogLevel.Warning,
        Message = "SQL Server sink not healthy ({Reason}); deferring replay of {PendingFileCount} SQL Server fallback file(s)")]
    public static partial void SqlServerFallbackSinkUnhealthy(ILogger logger, int pendingFileCount, string reason);

    [LoggerMessage(
        EventId = 2082,
        Level = LogLevel.Information,
        Message = "Replayed SQL Server fallback file {FileName}: {TotalCount} record(s) processed, {InsertedCount} newly inserted")]
    public static partial void SqlServerFallbackFileRecovered(ILogger logger, string fileName, int totalCount, int insertedCount);

    [LoggerMessage(
        EventId = 2083,
        Level = LogLevel.Warning,
        Message = "SQL Server fallback replay interrupted on {FileName} at offset {Offset}/{TotalCount}; rewriting remaining records")]
    public static partial void SqlServerFallbackReplayFailed(ILogger logger, string fileName, int offset, int totalCount, Exception exception);

    [LoggerMessage(
        EventId = 2084,
        Level = LogLevel.Error,
        Message = "Failed to rewrite remaining SQL Server fallback records for {FileName}")]
    public static partial void SqlServerFallbackRewriteFailed(ILogger logger, string fileName, Exception exception);

    [LoggerMessage(
        EventId = 2085,
        Level = LogLevel.Error,
        Message = "Unexpected error during SQL Server fallback compensation cycle")]
    public static partial void SqlServerFallbackCycleFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2090,
        Level = LogLevel.Information,
        Message = "Loaded persisted runtime database configuration from SQLite (SqlServerEnabled={SqlServerEnabled}, Table={TableName}, GlobalDedupSeconds={GlobalDedupSeconds})")]
    public static partial void RuntimeDatabaseConfigLoaded(
        ILogger logger,
        bool sqlServerEnabled,
        string tableName,
        int globalDedupSeconds);

    [LoggerMessage(
        EventId = 2091,
        Level = LogLevel.Information,
        Message = "Runtime database configuration hot-reloaded by {OperatorIp} (SqlServerEnabled={SqlServerEnabled}, Table={TableName}, BulkMode={BulkMode}, GlobalDedupSeconds={GlobalDedupSeconds})")]
    public static partial void RuntimeDatabaseConfigUpdated(
        ILogger logger,
        string operatorIp,
        bool sqlServerEnabled,
        string tableName,
        string bulkMode,
        int globalDedupSeconds);

    [LoggerMessage(
        EventId = 2092,
        Level = LogLevel.Warning,
        Message = "SQL Server batch dispatcher channel full; spilled trace record(s) directly to SQL Server fallback store (TotalSpilledSinceLastAlert={SpilledCount})")]
    public static partial void SqlServerDispatcherOverflowSpilled(ILogger logger, long spilledCount);

    [LoggerMessage(
        EventId = 2093,
        Level = LogLevel.Warning,
        Message = "Evicted oldest SSE subscriber {EvictedSubscriberId} due to MaxSseSubscribers limit ({MaxSubscribers})")]
    public static partial void RealtimeSubscriberEvicted(ILogger logger, Guid evictedSubscriberId, int maxSubscribers);
}

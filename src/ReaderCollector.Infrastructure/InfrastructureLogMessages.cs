using Microsoft.Extensions.Logging;

namespace ReaderCollector.Infrastructure;

internal static partial class InfrastructureLogMessages
{
    [LoggerMessage(
        EventId = 4001,
        Level = LogLevel.Information,
        Message = "SQLite database initialized in WAL mode at {DatabasePath}")]
    public static partial void DatabaseInitialized(ILogger logger, string databasePath);

    [LoggerMessage(
        EventId = 4002,
        Level = LogLevel.Warning,
        Message = "SQLite database write health check failed for {DatabasePath}: {Reason}")]
    public static partial void DatabaseHealthCheckFailed(ILogger logger, string databasePath, string reason);

    [LoggerMessage(
        EventId = 4003,
        Level = LogLevel.Information,
        Message = "Migrated SQLite table {TableName} by adding column {ColumnName}")]
    public static partial void DatabaseSchemaColumnAdded(ILogger logger, string tableName, string columnName);

    [LoggerMessage(
        EventId = 4004,
        Level = LogLevel.Warning,
        Message = "Failed to deserialize persisted runtime database config from system_settings; falling back to defaults")]
    public static partial void RuntimeDatabaseConfigDeserializeFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4010,
        Level = LogLevel.Error,
        Message = "Failed to write device log entry for {DeviceId}")]
    public static partial void DeviceLogWriteFailed(ILogger logger, string deviceId, Exception exception);

    [LoggerMessage(
        EventId = 4011,
        Level = LogLevel.Warning,
        Message = "Low disk space detected on {RootPath}: {FreeMb:F1} MB free (threshold: {MinFreeMb} MB)")]
    public static partial void LowDiskSpaceDetected(ILogger logger, string rootPath, double freeMb, int minFreeMb);

    [LoggerMessage(
        EventId = 4012,
        Level = LogLevel.Warning,
        Message = "Purged old log directory {DirectoryName} due to low disk space or retention policy")]
    public static partial void LogDirectoryPurged(ILogger logger, string directoryName);

    [LoggerMessage(
        EventId = 4013,
        Level = LogLevel.Warning,
        Message = "Failed to purge log directory {DirectoryPath}")]
    public static partial void LogDirectoryPurgeFailed(ILogger logger, string directoryPath, Exception exception);

    [LoggerMessage(
        EventId = 4014,
        Level = LogLevel.Warning,
        Message = "Failed to query disk space for path {Path}")]
    public static partial void DiskSpaceCheckFailed(ILogger logger, string path, Exception exception);

    [LoggerMessage(
        EventId = 4020,
        Level = LogLevel.Warning,
        Message = "Appended {Count} barcode record(s) to fallback spool file {FileName}")]
    public static partial void FallbackBatchAppended(ILogger logger, int count, string fileName);

    [LoggerMessage(
        EventId = 4021,
        Level = LogLevel.Warning,
        Message = "Skipped malformed JSONL line {LineNumber} in fallback spool file {FilePath}")]
    public static partial void FallbackMalformedLineSkipped(ILogger logger, int lineNumber, string filePath, Exception exception);

    [LoggerMessage(
        EventId = 4022,
        Level = LogLevel.Information,
        Message = "Saved atomic device configuration snapshot ({Count} devices) to {SnapshotPath}")]
    public static partial void ConfigSnapshotSaved(ILogger logger, int count, string snapshotPath);

    [LoggerMessage(
        EventId = 4023,
        Level = LogLevel.Error,
        Message = "SQLite fallback spool directory exceeded {CapMb} MB disk cap; evicted oldest pending file {FileName} ({SizeBytes} bytes)")]
    public static partial void FallbackDiskCapEvicted(ILogger logger, long capMb, string fileName, long sizeBytes);

    [LoggerMessage(
        EventId = 4030,
        Level = LogLevel.Warning,
        Message = "Failed to enumerate network interfaces")]
    public static partial void NetworkInterfaceEnumerationFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4040,
        Level = LogLevel.Information,
        Message = "Ensured SQL Server trace table schema {TableName}")]
    public static partial void SqlServerSchemaEnsured(ILogger logger, string tableName);

    [LoggerMessage(
        EventId = 4041,
        Level = LogLevel.Debug,
        Message = "SQL Server batch ({Mode}) written to {TableName}: attempted={Attempted}, inserted={Inserted}, deduplicated={Deduplicated}")]
    public static partial void SqlServerBatchWritten(ILogger logger, string mode, string tableName, int attempted, int inserted, int deduplicated);

    [LoggerMessage(
        EventId = 4042,
        Level = LogLevel.Warning,
        Message = "SQL Server health check failed for {TableName}: {Reason}")]
    public static partial void SqlServerHealthCheckFailed(ILogger logger, string tableName, string reason);

    [LoggerMessage(
        EventId = 4043,
        Level = LogLevel.Warning,
        Message = "Appended {Count} panel trace record(s) to SQL Server fallback spool file {FileName}")]
    public static partial void SqlServerFallbackBatchAppended(ILogger logger, int count, string fileName);

    [LoggerMessage(
        EventId = 4044,
        Level = LogLevel.Warning,
        Message = "Skipped malformed JSONL line {LineNumber} in SQL Server fallback spool file {FilePath}")]
    public static partial void SqlServerFallbackMalformedLineSkipped(ILogger logger, int lineNumber, string filePath, Exception exception);

    [LoggerMessage(
        EventId = 4045,
        Level = LogLevel.Error,
        Message = "SQL Server fallback spool directory exceeded {CapMb} MB disk cap; evicted oldest pending file {FileName} ({SizeBytes} bytes)")]
    public static partial void SqlServerFallbackDiskCapEvicted(ILogger logger, long capMb, string fileName, long sizeBytes);
}

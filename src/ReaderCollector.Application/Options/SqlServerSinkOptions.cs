namespace ReaderCollector.Application.Options;

public sealed class SqlServerSinkOptions
{
    public const string SectionName = "SqlServerSink";

    public bool Enabled { get; set; }
    public string ConnectionString { get; set; } = string.Empty;
    public string TableName { get; set; } = "dbo.PANEL_TRACE";
    public int BatchSize { get; set; } = 100;
    public int BatchFlushIntervalMs { get; set; } = 500;
    public int ChannelCapacity { get; set; } = 20000;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public string BulkWriteMode { get; set; } = "SqlBulkCopy";
    public bool EnableDatabaseDedupCheck { get; set; } = true;
    public int DedupWindowSeconds { get; set; }
    public bool SkipNoRead { get; set; } = true;
    public bool UseUtcDateTime { get; set; }
    public bool AutoCreateTableIfNotExists { get; set; }
    public string FallbackDirectory { get; set; } = "fallback_sqlserver";
    public int FallbackScanIntervalSeconds { get; set; } = 30;

    public string ResolveFallbackDirectory(CollectorOptions collectorOptions)
    {
        ArgumentNullException.ThrowIfNull(collectorOptions);
        var effectiveDirectory = string.IsNullOrWhiteSpace(FallbackDirectory)
            ? "fallback_sqlserver"
            : FallbackDirectory;
        return collectorOptions.ResolvePath(effectiveDirectory);
    }
}

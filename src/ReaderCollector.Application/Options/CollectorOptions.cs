namespace ReaderCollector.Application.Options;

public sealed class CollectorOptions
{
    public const string SectionName = "Collector";

    public string BaseDirectory { get; set; } = string.Empty;
    public string DataDirectory { get; set; } = "data";
    public string LogsDirectory { get; set; } = "logs";
    public string FallbackDirectory { get; set; } = "fallback";
    public string ConfigDirectory { get; set; } = "config";
    public string DatabasePath { get; set; } = "data/collector.db";

    public int LogMaxFileSizeMb { get; set; } = 20;
    public int LogRetentionDays { get; set; } = 30;
    public int DbRetentionDays { get; set; } = 90;
    public int MinFreeDiskMb { get; set; } = 500;

    public int PipelineCapacity { get; set; } = 10000;
    public int BatchSize { get; set; } = 50;
    public int BatchFlushIntervalMs { get; set; } = 100;
    public int FallbackScanIntervalSeconds { get; set; } = 30;
    public int IngestDedupWindowSeconds { get; set; } = 0;

    public int DedupCacheMaxEntries { get; set; } = 50_000;
    public int MaxActiveSessions { get; set; } = 1_000;
    public int MaxTrackedAuthIps { get; set; } = 10_000;
    public int MaxSseSubscribers { get; set; } = 64;
    public int MaxLogEntryChars { get; set; } = 4_096;
    public int MaxFallbackDiskMb { get; set; } = 256;

    public int SessionTimeoutHours { get; set; } = 12;
    public string InitialAccessKey { get; set; } = string.Empty;
    public string[] AllowedClientCidrs { get; set; } = Array.Empty<string>();

    public string GetEffectiveBaseDirectory() =>
        string.IsNullOrWhiteSpace(BaseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(BaseDirectory);

    public string ResolvePath(string relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            return GetEffectiveBaseDirectory();
        }

        if (Path.IsPathRooted(relativeOrAbsolute))
        {
            return Path.GetFullPath(relativeOrAbsolute);
        }

        return Path.GetFullPath(Path.Combine(GetEffectiveBaseDirectory(), relativeOrAbsolute));
    }

    public string GetDataDirectoryPath() => ResolvePath(DataDirectory);
    public string GetLogsDirectoryPath() => ResolvePath(LogsDirectory);
    public string GetFallbackDirectoryPath() => ResolvePath(FallbackDirectory);
    public string GetConfigDirectoryPath() => ResolvePath(ConfigDirectory);
    public string GetDatabaseFilePath() => ResolvePath(DatabasePath);
}

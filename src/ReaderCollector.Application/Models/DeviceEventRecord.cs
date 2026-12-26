namespace ReaderCollector.Application.Models;

public static class EventLogLevels
{
    public const string Info = "INFO";
    public const string Warn = "WARN";
    public const string Error = "ERROR";
}

public static class EventLogCategories
{
    public const string Connection = "CONNECTION";
    public const string Protocol = "PROTOCOL";
    public const string Fallback = "FALLBACK";
    public const string SqlServer = "SQLSERVER";
    public const string Audit = "AUDIT";
    public const string System = "SYSTEM";
}

public sealed record DeviceEventRecord
{
    public long Id { get; init; }
    public string DeviceId { get; init; } = string.Empty;
    public string NetworkZone { get; init; } = string.Empty;
    public string Level { get; init; } = EventLogLevels.Info;
    public string Category { get; init; } = EventLogCategories.System;
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset OccurredAt { get; init; }
}

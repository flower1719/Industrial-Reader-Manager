namespace ReaderCollector.Application.Models;

public sealed record SystemHealthSnapshot(
    string Status,
    DateTimeOffset StartedAt,
    long UptimeSeconds,
    bool DatabaseHealthy,
    string DatabaseMessage,
    double DiskFreeMb,
    bool DiskLowWarning,
    long PendingFallbackCount,
    int TotalDevices,
    int OnlineDevices,
    int FaultedDevices,
    bool SqlServerEnabled = false,
    bool SqlServerHealthy = true,
    string SqlServerMessage = "未启用",
    long SqlServerPendingFallbackCount = 0,
    double WorkingSetMb = 0,
    double ManagedHeapMb = 0,
    int DedupCacheCount = 0,
    int DedupCacheCapacity = 0,
    long DroppedLogCount = 0,
    int ActiveSseClients = 0);

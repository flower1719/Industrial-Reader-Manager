using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public sealed record ExternalSinkBatchResult(
    int AttemptedCount,
    int InsertedCount,
    int DeduplicatedCount)
{
    internal void EnsureAllAttempted(int expectedCount)
    {
        // An idempotent replay can insert zero rows, but must attempt every record.
        if (AttemptedCount != expectedCount)
        {
            throw new InvalidOperationException($"SQL Server 批次未全部处理，已尝试 {AttemptedCount}/{expectedCount} 条。");
        }
    }
}

public interface IExternalTraceSink
{
    bool IsEnabled { get; }

    Task EnsureSchemaAsync(CancellationToken ct = default);

    Task<ExternalSinkBatchResult> InsertBatchAsync(
        IReadOnlyList<PanelTraceRecord> batch,
        int dedupWindowSeconds,
        bool isReplay = false,
        CancellationToken ct = default);

    Task<(bool Healthy, string Message)> CheckHealthAsync(CancellationToken ct = default);

    Task<(bool Healthy, string Message)> TestConnectionAsync(
        RuntimeDatabaseConfig config,
        CancellationToken ct = default) => CheckHealthAsync(ct);
}

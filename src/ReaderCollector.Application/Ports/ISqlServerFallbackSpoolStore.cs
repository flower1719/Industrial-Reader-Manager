using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface ISqlServerFallbackSpoolStore
{
    Task AppendBatchAsync(IReadOnlyList<PanelTraceRecord> records, CancellationToken ct = default);
    Task<IReadOnlyList<FallbackPendingFile>> ListPendingFilesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PanelTraceRecord>> ReadFileAsync(string filePath, CancellationToken ct = default);
    Task RewriteRemainingAsync(string filePath, IReadOnlyList<PanelTraceRecord> remaining, CancellationToken ct = default);
    Task DeleteFileAsync(string filePath, CancellationToken ct = default);
    Task<long> GetPendingRecordCountAsync(CancellationToken ct = default);
}

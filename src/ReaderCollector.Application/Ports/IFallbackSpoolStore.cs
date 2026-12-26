using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public sealed record FallbackPendingFile(
    string FilePath,
    string FileName,
    long SizeBytes,
    DateTimeOffset CreatedAt);

public interface IFallbackSpoolStore
{
    Task AppendBatchAsync(IReadOnlyList<BarcodeRecord> records, CancellationToken ct = default);
    Task<IReadOnlyList<FallbackPendingFile>> ListPendingFilesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<BarcodeRecord>> ReadFileAsync(string filePath, CancellationToken ct = default);
    Task RewriteRemainingAsync(string filePath, IReadOnlyList<BarcodeRecord> remaining, CancellationToken ct = default);
    Task DeleteFileAsync(string filePath, CancellationToken ct = default);
    Task<long> GetPendingRecordCountAsync(CancellationToken ct = default);
}

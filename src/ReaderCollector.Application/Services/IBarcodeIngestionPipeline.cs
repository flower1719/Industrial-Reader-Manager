using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Services;

public interface IBarcodeIngestionPipeline
{
    ValueTask EnqueueAsync(ReaderMessage message, CancellationToken ct = default);
    Task CompleteAndDrainAsync(TimeSpan timeout);
}

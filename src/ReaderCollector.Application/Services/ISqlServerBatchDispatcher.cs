using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Services;

public interface ISqlServerBatchDispatcher
{
    bool IsEnabled { get; }
    ValueTask EnqueueAsync(PanelTraceRecord record, CancellationToken ct = default);
    Task CompleteAndDrainAsync(TimeSpan timeout);
}

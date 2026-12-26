namespace ReaderCollector.Application.Services;

public interface ISqlServerFallbackCompensationService
{
    Task<int> RunOnceAsync(CancellationToken ct = default);
    Task<long> GetPendingCountAsync(CancellationToken ct = default);
}

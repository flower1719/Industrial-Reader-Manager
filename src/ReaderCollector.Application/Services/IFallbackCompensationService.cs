namespace ReaderCollector.Application.Services;

public interface IFallbackCompensationService
{
    Task<int> RunOnceAsync(CancellationToken ct = default);
    Task<long> GetPendingCountAsync(CancellationToken ct = default);
}

using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Services;

public interface ISystemHealthService
{
    Task<SystemHealthSnapshot> GetHealthAsync(CancellationToken ct = default);
}

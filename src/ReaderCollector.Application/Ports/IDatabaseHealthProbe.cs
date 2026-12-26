namespace ReaderCollector.Application.Ports;

public interface IDatabaseHealthProbe
{
    Task<(bool Healthy, string Message)> CheckWritableAsync(CancellationToken ct = default);
}

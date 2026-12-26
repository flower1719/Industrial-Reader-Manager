namespace ReaderCollector.Application.Ports;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken ct = default);
}

using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public interface IDatabaseConfigStore
{
    Task<RuntimeDatabaseConfig?> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(RuntimeDatabaseConfig config, CancellationToken ct = default);
    (string Path, double SizeMb) GetSqliteFileInfo();
}

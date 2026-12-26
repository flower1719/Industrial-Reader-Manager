using Microsoft.Data.Sqlite;

namespace ReaderCollector.Infrastructure.Persistence;

public interface IDbConnectionFactory
{
    string DatabaseFilePath { get; }
    Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default);
}

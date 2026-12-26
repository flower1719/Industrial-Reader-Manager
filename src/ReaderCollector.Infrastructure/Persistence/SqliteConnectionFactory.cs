using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Options;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteConnectionFactory : IDbConnectionFactory
{
    private readonly string _databaseFilePath;
    private readonly string _connectionString;

    public SqliteConnectionFactory(IOptions<CollectorOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _databaseFilePath = options.Value.GetDatabaseFilePath();

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 5,
            Pooling = false
        };

        _connectionString = builder.ConnectionString;
    }

    public string DatabaseFilePath => _databaseFilePath;

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(_databaseFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var pragmaCommand = connection.CreateCommand();
            pragmaCommand.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;";
            await pragmaCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

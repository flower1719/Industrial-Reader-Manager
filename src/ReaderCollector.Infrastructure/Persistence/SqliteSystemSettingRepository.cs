using Microsoft.Data.Sqlite;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteSystemSettingRepository : ISystemSettingRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public SqliteSystemSettingRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_value FROM system_settings WHERE setting_key = @key LIMIT 1;";
        command.Parameters.Add(new SqliteParameter("@key", SqliteType.Text) { Value = key });

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return reader.GetString(0);
        }

        return null;
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO system_settings (setting_key, setting_value, updated_at)
            VALUES (@key, @value, @updated_at)
            ON CONFLICT(setting_key) DO UPDATE SET
                setting_value = excluded.setting_value,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.Add(new SqliteParameter("@key", SqliteType.Text) { Value = key });
        command.Parameters.Add(new SqliteParameter("@value", SqliteType.Text) { Value = value });
        command.Parameters.Add(new SqliteParameter("@updated_at", SqliteType.Text)
        {
            Value = SqliteTimestamp.Format(DateTimeOffset.UtcNow)
        });

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_key, setting_value FROM system_settings ORDER BY setting_key ASC;";

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            settings[reader.GetString(0)] = reader.GetString(1);
        }

        return settings;
    }
}

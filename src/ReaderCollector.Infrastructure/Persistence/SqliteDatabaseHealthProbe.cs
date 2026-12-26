using System.Data;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteDatabaseHealthProbe : IDatabaseHealthProbe
{
    private const string ProbeWriteSql = """
        INSERT OR REPLACE INTO system_settings (setting_key, setting_value, updated_at)
        VALUES ('__health_probe__', '1', '1');
        """;

    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ILogger<SqliteDatabaseHealthProbe> _logger;

    public SqliteDatabaseHealthProbe(
        IDbConnectionFactory connectionFactory,
        ILogger<SqliteDatabaseHealthProbe> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<(bool Healthy, string Message)> CheckWritableAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = ProbeWriteSql;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return (true, "OK");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            InfrastructureLogMessages.DatabaseHealthCheckFailed(_logger, _connectionFactory.DatabaseFilePath, ex.Message);
            return (false, ex.Message);
        }
    }
}

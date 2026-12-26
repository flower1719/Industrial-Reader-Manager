using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteEventLogRepository : IEventLogRepository
{
    private const string InsertSql = """
        INSERT INTO device_events (device_id, level, category, message, occurred_at)
        VALUES (@device_id, @level, @category, @message, @occurred_at);
        """;

    private readonly IDbConnectionFactory _connectionFactory;

    public SqliteEventLogRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task InsertAsync(DeviceEventRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = InsertSql;

        var occurredAt = record.OccurredAt == default ? DateTimeOffset.UtcNow : record.OccurredAt;
        command.Parameters.Add(new SqliteParameter("@device_id", SqliteType.Text) { Value = record.DeviceId ?? string.Empty });
        command.Parameters.Add(new SqliteParameter("@level", SqliteType.Text) { Value = record.Level ?? EventLogLevels.Info });
        command.Parameters.Add(new SqliteParameter("@category", SqliteType.Text) { Value = record.Category ?? EventLogCategories.System });
        command.Parameters.Add(new SqliteParameter("@message", SqliteType.Text) { Value = record.Message ?? string.Empty });
        command.Parameters.Add(new SqliteParameter("@occurred_at", SqliteType.Text) { Value = SqliteTimestamp.Format(occurredAt) });

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> InsertBatchAsync(IReadOnlyList<DeviceEventRecord> records, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return 0;
        }

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = InsertSql;

            var pDeviceId = new SqliteParameter("@device_id", SqliteType.Text);
            var pLevel = new SqliteParameter("@level", SqliteType.Text);
            var pCategory = new SqliteParameter("@category", SqliteType.Text);
            var pMessage = new SqliteParameter("@message", SqliteType.Text);
            var pOccurredAt = new SqliteParameter("@occurred_at", SqliteType.Text);

            command.Parameters.Add(pDeviceId);
            command.Parameters.Add(pLevel);
            command.Parameters.Add(pCategory);
            command.Parameters.Add(pMessage);
            command.Parameters.Add(pOccurredAt);

            var inserted = 0;
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                var occurredAt = record.OccurredAt == default ? DateTimeOffset.UtcNow : record.OccurredAt;

                pDeviceId.Value = record.DeviceId ?? string.Empty;
                pLevel.Value = record.Level ?? EventLogLevels.Info;
                pCategory.Value = record.Category ?? EventLogCategories.System;
                pMessage.Value = record.Message ?? string.Empty;
                pOccurredAt.Value = SqliteTimestamp.Format(occurredAt);

                inserted += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return inserted;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<PagedResult<DeviceEventRecord>> QueryAsync(EventLogQueryFilter filter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var page = filter.EffectivePage;
        var pageSize = filter.EffectivePageSize;
        var offset = (long)(page - 1) * pageSize;

        var whereBuilder = new StringBuilder();
        var filterParams = new List<SqliteParameter>();

        if (!string.IsNullOrWhiteSpace(filter.NetworkZone))
        {
            AppendCondition(whereBuilder, "d.network_zone = @network_zone");
            filterParams.Add(new SqliteParameter("@network_zone", SqliteType.Text) { Value = filter.NetworkZone.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(filter.DeviceId))
        {
            AppendCondition(whereBuilder, "e.device_id = @device_id");
            filterParams.Add(new SqliteParameter("@device_id", SqliteType.Text) { Value = filter.DeviceId.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(filter.Category))
        {
            AppendCondition(whereBuilder, "e.category = @category COLLATE NOCASE");
            filterParams.Add(new SqliteParameter("@category", SqliteType.Text) { Value = filter.Category.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(filter.Level))
        {
            AppendCondition(whereBuilder, "e.level = @level COLLATE NOCASE");
            filterParams.Add(new SqliteParameter("@level", SqliteType.Text) { Value = filter.Level.Trim() });
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            AppendCondition(whereBuilder, @"(e.message LIKE @keyword ESCAPE '\' OR e.device_id LIKE @keyword ESCAPE '\' OR e.category LIKE @keyword ESCAPE '\')");
            filterParams.Add(new SqliteParameter("@keyword", SqliteType.Text)
            {
                Value = SqliteTimestamp.EscapeLikePattern(filter.Keyword.Trim())
            });
        }

        if (filter.From.HasValue)
        {
            AppendCondition(whereBuilder, "e.occurred_at >= @from");
            filterParams.Add(new SqliteParameter("@from", SqliteType.Text) { Value = SqliteTimestamp.Format(filter.From.Value) });
        }

        if (filter.To.HasValue)
        {
            AppendCondition(whereBuilder, "e.occurred_at <= @to");
            filterParams.Add(new SqliteParameter("@to", SqliteType.Text) { Value = SqliteTimestamp.Format(filter.To.Value) });
        }

        var whereClause = whereBuilder.Length > 0 ? "WHERE " + whereBuilder : string.Empty;

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);

        long totalCount;
        await using (var countCmd = connection.CreateCommand())
        {
            countCmd.CommandText = $"""
                SELECT COUNT(1)
                FROM device_events e
                LEFT JOIN devices d ON e.device_id = d.device_id
                {whereClause};
                """;
            AddClonedParameters(countCmd, filterParams);

            var scalar = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            totalCount = scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        if (totalCount == 0)
        {
            return new PagedResult<DeviceEventRecord>(Array.Empty<DeviceEventRecord>(), 0, page, pageSize);
        }

        var items = new List<DeviceEventRecord>(pageSize);
        await using (var queryCmd = connection.CreateCommand())
        {
            queryCmd.CommandText = $"""
                SELECT
                    e.id,
                    e.device_id,
                    COALESCE(d.network_zone, ''),
                    e.level,
                    e.category,
                    e.message,
                    e.occurred_at
                FROM device_events e
                LEFT JOIN devices d ON e.device_id = d.device_id
                {whereClause}
                ORDER BY e.occurred_at DESC, e.id DESC
                LIMIT @limit OFFSET @offset;
                """;
            AddClonedParameters(queryCmd, filterParams);
            queryCmd.Parameters.Add(new SqliteParameter("@limit", SqliteType.Integer) { Value = pageSize });
            queryCmd.Parameters.Add(new SqliteParameter("@offset", SqliteType.Integer) { Value = offset });

            await using var reader = await queryCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                items.Add(new DeviceEventRecord
                {
                    Id = reader.GetInt64(0),
                    DeviceId = reader.GetString(1),
                    NetworkZone = reader.GetString(2),
                    Level = reader.GetString(3),
                    Category = reader.GetString(4),
                    Message = reader.GetString(5),
                    OccurredAt = SqliteTimestamp.Parse(reader.GetString(6))
                });
            }
        }

        return new PagedResult<DeviceEventRecord>(items, totalCount, page, pageSize);
    }

    public async Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);

        int deleted;
        await using (var deleteCmd = connection.CreateCommand())
        {
            deleteCmd.CommandText = "DELETE FROM device_events WHERE occurred_at < @cutoff;";
            deleteCmd.Parameters.Add(new SqliteParameter("@cutoff", SqliteType.Text) { Value = SqliteTimestamp.Format(cutoff) });
            deleted = await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (deleted > 0)
        {
            await using var vacuumCmd = connection.CreateCommand();
            vacuumCmd.CommandText = "PRAGMA incremental_vacuum;";
            await vacuumCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return deleted;
    }

    private static void AppendCondition(StringBuilder builder, string condition)
    {
        if (builder.Length > 0)
        {
            builder.Append(" AND ");
        }

        builder.Append(condition);
    }

    private static void AddClonedParameters(SqliteCommand command, List<SqliteParameter> source)
    {
        for (var i = 0; i < source.Count; i++)
        {
            var p = source[i];
            command.Parameters.Add(new SqliteParameter(p.ParameterName, p.SqliteType) { Value = p.Value });
        }
    }
}

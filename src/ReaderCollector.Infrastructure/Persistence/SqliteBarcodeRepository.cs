using System.Text;
using Microsoft.Data.Sqlite;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteBarcodeRepository : IBarcodeRepository
{
    private const string InsertSql = """
        INSERT INTO barcode_records (event_uuid, device_id, barcode, raw_payload, is_no_read, received_at)
        VALUES (@event_uuid, @device_id, @barcode, @raw_payload, @is_no_read, @received_at);
        """;

    private const string InsertIdempotentSql = """
        INSERT OR IGNORE INTO barcode_records (event_uuid, device_id, barcode, raw_payload, is_no_read, received_at)
        VALUES (@event_uuid, @device_id, @barcode, @raw_payload, @is_no_read, @received_at);
        """;

    private const string TodayStatsSql = """
        WITH ranged AS (
            SELECT id, device_id, barcode, is_no_read, received_at
            FROM barcode_records
            WHERE received_at >= @from AND received_at < @to
        ),
        agg AS (
            SELECT
                device_id,
                COALESCE(SUM(CASE WHEN is_no_read = 0 THEN 1 ELSE 0 END), 0) AS ok_count,
                COALESCE(SUM(CASE WHEN is_no_read <> 0 THEN 1 ELSE 0 END), 0) AS no_read_count
            FROM ranged
            GROUP BY device_id
        ),
        latest AS (
            SELECT
                device_id,
                barcode,
                is_no_read,
                received_at,
                ROW_NUMBER() OVER (PARTITION BY device_id ORDER BY received_at DESC, id DESC) AS rn
            FROM ranged
        )
        SELECT
            a.device_id,
            a.ok_count,
            a.no_read_count,
            l.barcode,
            l.is_no_read,
            l.received_at
        FROM agg a
        LEFT JOIN latest l ON a.device_id = l.device_id AND l.rn = 1;
        """;

    private readonly IDbConnectionFactory _connectionFactory;

    public SqliteBarcodeRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task<int> InsertBatchAsync(IReadOnlyList<BarcodeRecord> records, CancellationToken ct = default) =>
        InsertBatchCoreAsync(records, InsertSql, ct);

    public Task<int> InsertBatchIdempotentAsync(IReadOnlyList<BarcodeRecord> records, CancellationToken ct = default) =>
        InsertBatchCoreAsync(records, InsertIdempotentSql, ct);

    public async Task<PagedResult<BarcodeRecord>> QueryAsync(BarcodeQueryFilter filter, CancellationToken ct = default)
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
            AppendCondition(whereBuilder, "b.device_id = @device_id");
            filterParams.Add(new SqliteParameter("@device_id", SqliteType.Text) { Value = filter.DeviceId.Trim() });
        }

        if (filter.IsNoRead.HasValue)
        {
            AppendCondition(whereBuilder, "b.is_no_read = @is_no_read");
            filterParams.Add(new SqliteParameter("@is_no_read", SqliteType.Integer) { Value = filter.IsNoRead.Value ? 1 : 0 });
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            AppendCondition(whereBuilder, @"(b.barcode LIKE @keyword ESCAPE '\' OR b.raw_payload LIKE @keyword ESCAPE '\' OR b.device_id LIKE @keyword ESCAPE '\')");
            filterParams.Add(new SqliteParameter("@keyword", SqliteType.Text)
            {
                Value = SqliteTimestamp.EscapeLikePattern(filter.Keyword.Trim())
            });
        }

        if (filter.From.HasValue)
        {
            AppendCondition(whereBuilder, "b.received_at >= @from");
            filterParams.Add(new SqliteParameter("@from", SqliteType.Text) { Value = SqliteTimestamp.Format(filter.From.Value) });
        }

        if (filter.To.HasValue)
        {
            AppendCondition(whereBuilder, "b.received_at <= @to");
            filterParams.Add(new SqliteParameter("@to", SqliteType.Text) { Value = SqliteTimestamp.Format(filter.To.Value) });
        }

        var whereClause = whereBuilder.Length > 0 ? "WHERE " + whereBuilder : string.Empty;

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);

        long totalCount;
        await using (var countCmd = connection.CreateCommand())
        {
            countCmd.CommandText = $"""
                SELECT COUNT(1)
                FROM barcode_records b
                LEFT JOIN devices d ON b.device_id = d.device_id
                {whereClause};
                """;
            AddClonedParameters(countCmd, filterParams);

            var scalar = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            totalCount = scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (totalCount == 0)
        {
            return new PagedResult<BarcodeRecord>(Array.Empty<BarcodeRecord>(), 0, page, pageSize);
        }

        var items = new List<BarcodeRecord>(pageSize);
        await using (var queryCmd = connection.CreateCommand())
        {
            queryCmd.CommandText = $"""
                SELECT
                    b.id,
                    b.event_uuid,
                    b.device_id,
                    COALESCE(d.network_zone, ''),
                    b.barcode,
                    b.raw_payload,
                    b.is_no_read,
                    b.received_at
                FROM barcode_records b
                LEFT JOIN devices d ON b.device_id = d.device_id
                {whereClause}
                ORDER BY b.received_at DESC, b.id DESC
                LIMIT @limit OFFSET @offset;
                """;
            AddClonedParameters(queryCmd, filterParams);
            queryCmd.Parameters.Add(new SqliteParameter("@limit", SqliteType.Integer) { Value = pageSize });
            queryCmd.Parameters.Add(new SqliteParameter("@offset", SqliteType.Integer) { Value = offset });

            await using var reader = await queryCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                items.Add(new BarcodeRecord
                {
                    Id = reader.GetInt64(0),
                    EventUuid = reader.GetString(1),
                    DeviceId = reader.GetString(2),
                    NetworkZone = reader.GetString(3),
                    Barcode = reader.GetString(4),
                    RawPayload = reader.GetString(5),
                    IsNoRead = reader.GetInt32(6) != 0,
                    ReceivedAt = SqliteTimestamp.Parse(reader.GetString(7))
                });
            }
        }

        return new PagedResult<BarcodeRecord>(items, totalCount, page, pageSize);
    }

    public async Task<IReadOnlyDictionary<string, DeviceDailyStats>> GetTodayStatsAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toExclusive,
        CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = TodayStatsSql;
        command.Parameters.Add(new SqliteParameter("@from", SqliteType.Text) { Value = SqliteTimestamp.Format(fromInclusive) });
        command.Parameters.Add(new SqliteParameter("@to", SqliteType.Text) { Value = SqliteTimestamp.Format(toExclusive) });

        var stats = new Dictionary<string, DeviceDailyStats>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var deviceId = reader.GetString(0);
            var okCount = reader.GetInt64(1);
            var noReadCount = reader.GetInt64(2);
            var lastBarcode = reader.IsDBNull(3) ? null : reader.GetString(3);
            var lastIsNoRead = !reader.IsDBNull(4) && reader.GetInt32(4) != 0;
            DateTimeOffset? lastReceivedAt = reader.IsDBNull(5)
                ? null
                : SqliteTimestamp.Parse(reader.GetString(5));

            stats[deviceId] = new DeviceDailyStats(
                deviceId,
                okCount,
                noReadCount,
                lastBarcode,
                lastIsNoRead,
                lastReceivedAt);
        }

        return stats;
    }

    public async Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);

        int deleted;
        await using (var deleteCmd = connection.CreateCommand())
        {
            deleteCmd.CommandText = "DELETE FROM barcode_records WHERE received_at < @cutoff;";
            deleteCmd.Parameters.Add(new SqliteParameter("@cutoff", SqliteType.Text) { Value = SqliteTimestamp.Format(cutoff) });
            deleted = await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var vacuumCmd = connection.CreateCommand())
        {
            vacuumCmd.CommandText = "PRAGMA incremental_vacuum;";
            await vacuumCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return deleted;
    }

    private async Task<int> InsertBatchCoreAsync(
        IReadOnlyList<BarcodeRecord> records,
        string sql,
        CancellationToken ct)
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
            command.CommandText = sql;

            var pEventUuid = new SqliteParameter("@event_uuid", SqliteType.Text);
            var pDeviceId = new SqliteParameter("@device_id", SqliteType.Text);
            var pBarcode = new SqliteParameter("@barcode", SqliteType.Text);
            var pRawPayload = new SqliteParameter("@raw_payload", SqliteType.Text);
            var pIsNoRead = new SqliteParameter("@is_no_read", SqliteType.Integer);
            var pReceivedAt = new SqliteParameter("@received_at", SqliteType.Text);

            command.Parameters.Add(pEventUuid);
            command.Parameters.Add(pDeviceId);
            command.Parameters.Add(pBarcode);
            command.Parameters.Add(pRawPayload);
            command.Parameters.Add(pIsNoRead);
            command.Parameters.Add(pReceivedAt);

            var inserted = 0;
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                var receivedAt = record.ReceivedAt == default ? DateTimeOffset.UtcNow : record.ReceivedAt;

                pEventUuid.Value = string.IsNullOrWhiteSpace(record.EventUuid)
                    ? Guid.NewGuid().ToString("N")
                    : record.EventUuid;
                pDeviceId.Value = record.DeviceId ?? string.Empty;
                pBarcode.Value = record.Barcode ?? string.Empty;
                pRawPayload.Value = record.RawPayload ?? string.Empty;
                pIsNoRead.Value = record.IsNoRead ? 1 : 0;
                pReceivedAt.Value = SqliteTimestamp.Format(receivedAt);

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

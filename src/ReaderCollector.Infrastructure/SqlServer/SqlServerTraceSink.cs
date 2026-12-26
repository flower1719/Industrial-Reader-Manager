using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;

namespace ReaderCollector.Infrastructure.SqlServer;

public sealed class SqlServerTraceSink : IExternalTraceSink
{
    public const int MaxMultiRowChunkSize = 150;
    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(5);

    private readonly IRuntimeDatabaseConfigService _configService;
    private readonly ILogger<SqlServerTraceSink> _logger;

    public SqlServerTraceSink(
        IRuntimeDatabaseConfigService configService,
        ILogger<SqlServerTraceSink> logger)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsEnabled
    {
        get
        {
            var cfg = _configService.Current;
            return cfg.SqlServerEnabled && cfg.HasEffectiveConnection;
        }
    }

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        var cfg = _configService.Current;
        if (!cfg.SqlServerEnabled || !cfg.SqlServerAutoCreateTableIfNotExists)
        {
            return;
        }

        var connectionString = cfg.BuildEffectiveConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var safeTable = SqlTableNameValidator.ValidateAndQuote(cfg.SqlServerTableName);
        var ddlSql = BuildEnsureSchemaSql(cfg.SqlServerTableName);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandTimeout = ResolveCommandTimeout(cfg);
        command.CommandText = ddlSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        InfrastructureLogMessages.SqlServerSchemaEnsured(_logger, safeTable);
    }

    public async Task<ExternalSinkBatchResult> InsertBatchAsync(
        IReadOnlyList<PanelTraceRecord> batch,
        int dedupWindowSeconds,
        bool isReplay = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (batch.Count == 0)
        {
            return new ExternalSinkBatchResult(0, 0, 0);
        }

        // SQL Server may be disabled after enqueue or between replay chunks.
        var cfg = _configService.Current;
        var connectionString = cfg.BuildEffectiveConnectionString();
        if (!cfg.SqlServerEnabled || string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("SQL Server 已停用或连接未配置，本批次未写入。");
        }

        var safeTable = SqlTableNameValidator.ValidateAndQuote(cfg.SqlServerTableName);
        var effectiveDbDedupSec = (!isReplay && cfg.SqlServerEnableDatabaseDedupCheck && dedupWindowSeconds > 0)
            ? dedupWindowSeconds
            : 0;
        var commandTimeout = ResolveCommandTimeout(cfg);

        if (string.Equals(cfg.SqlServerBulkWriteMode, "MultiRowInsert", StringComparison.OrdinalIgnoreCase))
        {
            var result = await InsertViaMultiRowValuesAsync(
                connectionString,
                cfg.SqlServerUseUtcDateTime,
                safeTable,
                batch,
                effectiveDbDedupSec,
                commandTimeout,
                ct).ConfigureAwait(false);

            InfrastructureLogMessages.SqlServerBatchWritten(
                _logger,
                "MultiRowInsert",
                safeTable,
                result.AttemptedCount,
                result.InsertedCount,
                result.DeduplicatedCount);
            return result;
        }
        else
        {
            var result = await InsertViaSqlBulkCopyAsync(
                connectionString,
                cfg.SqlServerUseUtcDateTime,
                safeTable,
                batch,
                effectiveDbDedupSec,
                commandTimeout,
                ct).ConfigureAwait(false);

            InfrastructureLogMessages.SqlServerBatchWritten(
                _logger,
                "SqlBulkCopy",
                safeTable,
                result.AttemptedCount,
                result.InsertedCount,
                result.DeduplicatedCount);
            return result;
        }
    }

    public Task<(bool Healthy, string Message)> CheckHealthAsync(CancellationToken ct = default)
    {
        var cfg = _configService.Current;
        if (!cfg.SqlServerEnabled)
        {
            return Task.FromResult((true, "未启用"));
        }

        return TestConnectionAsync(cfg, ct);
    }

    public async Task<(bool Healthy, string Message)> TestConnectionAsync(
        RuntimeDatabaseConfig config,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        var connectionString = config.BuildEffectiveConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return (false, "未配置 SQL Server 服务器地址或连接字符串");
        }

        string safeTable;
        try
        {
            safeTable = SqlTableNameValidator.ValidateAndQuote(config.SqlServerTableName);
        }
        catch (ArgumentException ex)
        {
            InfrastructureLogMessages.SqlServerHealthCheckFailed(_logger, config.SqlServerTableName ?? string.Empty, ex.Message);
            return (false, $"目标表名配置非法：{ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HealthCheckTimeout);

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(timeoutCts.Token).ConfigureAwait(false);

            await using (var pingCmd = connection.CreateCommand())
            {
                pingCmd.CommandTimeout = 5;
                pingCmd.CommandText = "SELECT 1;";
                await pingCmd.ExecuteScalarAsync(timeoutCts.Token).ConfigureAwait(false);
            }

            if (!config.SqlServerAutoCreateTableIfNotExists)
            {
                await using var tableCmd = connection.CreateCommand();
                tableCmd.CommandTimeout = 5;
                tableCmd.CommandText = "SELECT OBJECT_ID(@tableName, N'U');";
                tableCmd.Parameters.Add(new SqlParameter("@tableName", SqlDbType.NVarChar, 261) { Value = safeTable });

                var objectId = await tableCmd.ExecuteScalarAsync(timeoutCts.Token).ConfigureAwait(false);
                if (objectId is null or DBNull)
                {
                    var missingMsg = $"已连接 SQL Server，但目标表 {safeTable} 不存在（请先建表或启用自动建表）";
                    InfrastructureLogMessages.SqlServerHealthCheckFailed(_logger, safeTable, missingMsg);
                    return (false, missingMsg);
                }
            }

            return (true, $"连接正常（目标表 {safeTable}）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            const string timeoutMsg = "SQL Server 连接探测超时（超过 5 秒）";
            InfrastructureLogMessages.SqlServerHealthCheckFailed(_logger, safeTable, timeoutMsg);
            return (false, timeoutMsg);
        }
        catch (Exception ex)
        {
            InfrastructureLogMessages.SqlServerHealthCheckFailed(_logger, safeTable, ex.Message);
            return (false, ex.Message);
        }
    }

    public static string BuildEnsureSchemaSql(string tableName)
    {
        var (_, table, quotedTable) = SqlTableNameValidator.ParseAndValidate(tableName);
        var rawIndexName = $"IX_{table}_SUB_PANEL_TIME";
        var indexName = rawIndexName.Length <= 128 ? rawIndexName : rawIndexName[..128];

        return $"""
            IF OBJECT_ID(N'{quotedTable}', N'U') IS NULL
            BEGIN
                CREATE TABLE {quotedTable} (
                    MAIN_EQP_ID   NVARCHAR(64)  NULL,
                    MAIN_EQP_NAME NVARCHAR(128) NULL,
                    SUB_EQP_ID    NVARCHAR(64)  NOT NULL,
                    SUB_EQP_NAME  NVARCHAR(128) NULL,
                    DATE_TIME     DATETIME2(3)  NOT NULL,
                    LOT_ID        NVARCHAR(64)  NULL,
                    PANEL_ID      NVARCHAR(128) NOT NULL,
                    SLICE_TYPE    NVARCHAR(64)  NULL,
                    TRACE_TYPE    NVARCHAR(32)  NULL,
                    ID            NVARCHAR(36)  NOT NULL PRIMARY KEY
                );
                CREATE NONCLUSTERED INDEX [{indexName}]
                    ON {quotedTable} (SUB_EQP_ID, PANEL_ID, DATE_TIME DESC);
            END;
            """;
    }

    public static string BuildStageCreateSql() => """
        CREATE TABLE #StagePanelTrace (
            MAIN_EQP_ID   NVARCHAR(64)  NULL,
            MAIN_EQP_NAME NVARCHAR(128) NULL,
            SUB_EQP_ID    NVARCHAR(64)  NOT NULL,
            SUB_EQP_NAME  NVARCHAR(128) NULL,
            DATE_TIME     DATETIME2(3)  NOT NULL,
            LOT_ID        NVARCHAR(64)  NULL,
            PANEL_ID      NVARCHAR(128) NOT NULL,
            SLICE_TYPE    NVARCHAR(64)  NULL,
            TRACE_TYPE    NVARCHAR(32)  NULL,
            ID            NVARCHAR(36)  NOT NULL
        );
        """;

    public static string BuildStageMergeSql(string quotedTable)
    {
        var safeTable = SqlTableNameValidator.ValidateAndQuote(quotedTable);

        return $"""
            WITH dedup_id AS (
                SELECT
                    MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,
                    DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID,
                    ROW_NUMBER() OVER (PARTITION BY ID ORDER BY DATE_TIME ASC) AS id_rn
                FROM #StagePanelTrace
            ),
            dedup_panel AS (
                SELECT
                    MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,
                    DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID,
                    ROW_NUMBER() OVER (PARTITION BY SUB_EQP_ID, PANEL_ID ORDER BY DATE_TIME ASC, ID ASC) AS panel_rn
                FROM dedup_id
                WHERE id_rn = 1
            )
            INSERT INTO {safeTable} (
                MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,
                DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID
            )
            SELECT
                s.MAIN_EQP_ID, s.MAIN_EQP_NAME, s.SUB_EQP_ID, s.SUB_EQP_NAME,
                s.DATE_TIME, s.LOT_ID, s.PANEL_ID, s.SLICE_TYPE, s.TRACE_TYPE, s.ID
            FROM dedup_panel s
            WHERE (@dedupSec <= 0 OR s.panel_rn = 1)
              AND NOT EXISTS (
                  SELECT 1
                  FROM {safeTable} t
                  WHERE t.ID = s.ID
              )
              AND (
                  @dedupSec <= 0
                  OR NOT EXISTS (
                      SELECT 1
                      FROM {safeTable} t
                      WHERE t.SUB_EQP_ID = s.SUB_EQP_ID
                        AND t.PANEL_ID = s.PANEL_ID
                        AND t.DATE_TIME >= DATEADD(SECOND, -@dedupSec, s.DATE_TIME)
                  )
              );
            """;
    }

    public static string BuildMultiRowInsertSql(string quotedTable, int rowCount)
    {
        var safeTable = SqlTableNameValidator.ValidateAndQuote(quotedTable);
        ArgumentOutOfRangeException.ThrowIfLessThan(rowCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rowCount, MaxMultiRowChunkSize);

        var sb = new StringBuilder(512 + rowCount * 88);
        sb.AppendLine("WITH src (");
        sb.AppendLine("    MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,");
        sb.AppendLine("    DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID");
        sb.AppendLine(") AS (");
        sb.AppendLine("    SELECT v.MAIN_EQP_ID, v.MAIN_EQP_NAME, v.SUB_EQP_ID, v.SUB_EQP_NAME,");
        sb.AppendLine("           v.DATE_TIME, v.LOT_ID, v.PANEL_ID, v.SLICE_TYPE, v.TRACE_TYPE, v.ID");
        sb.AppendLine("    FROM (VALUES");

        for (var i = 0; i < rowCount; i++)
        {
            var idx = i.ToString(CultureInfo.InvariantCulture);
            sb.Append("        (@p").Append(idx).Append("_0, @p").Append(idx).Append("_1, @p")
              .Append(idx).Append("_2, @p").Append(idx).Append("_3, @p")
              .Append(idx).Append("_4, @p").Append(idx).Append("_5, @p")
              .Append(idx).Append("_6, @p").Append(idx).Append("_7, @p")
              .Append(idx).Append("_8, @p").Append(idx).Append("_9)");
            if (i < rowCount - 1)
            {
                sb.AppendLine(",");
            }
            else
            {
                sb.AppendLine();
            }
        }

        sb.AppendLine("    ) AS v (");
        sb.AppendLine("        MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,");
        sb.AppendLine("        DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID");
        sb.AppendLine("    )");
        sb.AppendLine("),");
        sb.AppendLine("dedup_id AS (");
        sb.AppendLine("    SELECT");
        sb.AppendLine("        MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,");
        sb.AppendLine("        DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID,");
        sb.AppendLine("        ROW_NUMBER() OVER (PARTITION BY ID ORDER BY DATE_TIME ASC) AS id_rn");
        sb.AppendLine("    FROM src");
        sb.AppendLine("),");
        sb.AppendLine("dedup_panel AS (");
        sb.AppendLine("    SELECT");
        sb.AppendLine("        MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,");
        sb.AppendLine("        DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID,");
        sb.AppendLine("        ROW_NUMBER() OVER (PARTITION BY SUB_EQP_ID, PANEL_ID ORDER BY DATE_TIME ASC, ID ASC) AS panel_rn");
        sb.AppendLine("    FROM dedup_id");
        sb.AppendLine("    WHERE id_rn = 1");
        sb.AppendLine(")");
        sb.Append("INSERT INTO ").Append(safeTable).AppendLine(" (");
        sb.AppendLine("    MAIN_EQP_ID, MAIN_EQP_NAME, SUB_EQP_ID, SUB_EQP_NAME,");
        sb.AppendLine("    DATE_TIME, LOT_ID, PANEL_ID, SLICE_TYPE, TRACE_TYPE, ID");
        sb.AppendLine(")");
        sb.AppendLine("SELECT");
        sb.AppendLine("    s.MAIN_EQP_ID, s.MAIN_EQP_NAME, s.SUB_EQP_ID, s.SUB_EQP_NAME,");
        sb.AppendLine("    s.DATE_TIME, s.LOT_ID, s.PANEL_ID, s.SLICE_TYPE, s.TRACE_TYPE, s.ID");
        sb.AppendLine("FROM dedup_panel s");
        sb.AppendLine("WHERE (@dedupSec <= 0 OR s.panel_rn = 1)");
        sb.AppendLine("  AND NOT EXISTS (");
        sb.AppendLine("      SELECT 1");
        sb.Append("      FROM ").Append(safeTable).AppendLine(" t");
        sb.AppendLine("      WHERE t.ID = s.ID");
        sb.AppendLine("  )");
        sb.AppendLine("  AND (");
        sb.AppendLine("      @dedupSec <= 0");
        sb.AppendLine("      OR NOT EXISTS (");
        sb.AppendLine("          SELECT 1");
        sb.Append("          FROM ").Append(safeTable).AppendLine(" t");
        sb.AppendLine("          WHERE t.SUB_EQP_ID = s.SUB_EQP_ID");
        sb.AppendLine("            AND t.PANEL_ID = s.PANEL_ID");
        sb.AppendLine("            AND t.DATE_TIME >= DATEADD(SECOND, -@dedupSec, s.DATE_TIME)");
        sb.AppendLine("      )");
        sb.AppendLine("  );");

        return sb.ToString();
    }

    private static async Task<ExternalSinkBatchResult> InsertViaSqlBulkCopyAsync(
        string connectionString,
        bool useUtcDateTime,
        string safeTable,
        IReadOnlyList<PanelTraceRecord> batch,
        int effectiveDbDedupSec,
        int commandTimeout,
        CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await using (var stageCmd = connection.CreateCommand())
            {
                stageCmd.Transaction = transaction;
                stageCmd.CommandTimeout = commandTimeout;
                stageCmd.CommandText = BuildStageCreateSql();
                await stageCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            using (var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
            {
                DestinationTableName = "#StagePanelTrace",
                BulkCopyTimeout = commandTimeout,
                BatchSize = batch.Count
            })
            {
                for (var i = 0; i < PanelTraceDataReader.ColumnNames.Length; i++)
                {
                    var columnName = PanelTraceDataReader.ColumnNames[i];
                    bulkCopy.ColumnMappings.Add(columnName, columnName);
                }

                using var reader = new PanelTraceDataReader(batch, useUtcDateTime);
                await bulkCopy.WriteToServerAsync(reader, ct).ConfigureAwait(false);
            }

            int inserted;
            await using (var mergeCmd = connection.CreateCommand())
            {
                mergeCmd.Transaction = transaction;
                mergeCmd.CommandTimeout = commandTimeout;
                mergeCmd.CommandText = BuildStageMergeSql(safeTable);
                mergeCmd.Parameters.Add(new SqlParameter("@dedupSec", SqlDbType.Int) { Value = effectiveDbDedupSec });

                var affected = await mergeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                inserted = Math.Max(0, affected);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new ExternalSinkBatchResult(batch.Count, inserted, Math.Max(0, batch.Count - inserted));
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<ExternalSinkBatchResult> InsertViaMultiRowValuesAsync(
        string connectionString,
        bool useUtcDateTime,
        string safeTable,
        IReadOnlyList<PanelTraceRecord> batch,
        int effectiveDbDedupSec,
        int commandTimeout,
        CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var totalInserted = 0;
            var offset = 0;

            while (offset < batch.Count)
            {
                var chunkCount = Math.Min(MaxMultiRowChunkSize, batch.Count - offset);
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandTimeout = commandTimeout;
                cmd.CommandText = BuildMultiRowInsertSql(safeTable, chunkCount);
                cmd.Parameters.Add(new SqlParameter("@dedupSec", SqlDbType.Int) { Value = effectiveDbDedupSec });

                for (var i = 0; i < chunkCount; i++)
                {
                    var rec = batch[offset + i];
                    var idx = i.ToString(CultureInfo.InvariantCulture);
                    var effectiveTs = rec.DateTime == default ? DateTimeOffset.Now : rec.DateTime;
                    var sqlDateTime = useUtcDateTime ? effectiveTs.UtcDateTime : effectiveTs.LocalDateTime;
                    var idValue = string.IsNullOrWhiteSpace(rec.Id) ? Guid.NewGuid().ToString("D") : rec.Id;

                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_0", SqlDbType.NVarChar) { Value = rec.MainEqpId ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_1", SqlDbType.NVarChar) { Value = rec.MainEqpName ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_2", SqlDbType.NVarChar) { Value = rec.SubEqpId ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_3", SqlDbType.NVarChar) { Value = rec.SubEqpName ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_4", SqlDbType.DateTime2) { Scale = 3, Value = sqlDateTime });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_5", SqlDbType.NVarChar) { Value = rec.LotId ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_6", SqlDbType.NVarChar) { Value = rec.PanelId ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_7", SqlDbType.NVarChar) { Value = rec.SliceType ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_8", SqlDbType.NVarChar) { Value = rec.TraceType ?? string.Empty });
                    cmd.Parameters.Add(new SqlParameter($"@p{idx}_9", SqlDbType.NVarChar) { Value = idValue });
                }

                var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                totalInserted += Math.Max(0, affected);
                offset += chunkCount;
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new ExternalSinkBatchResult(batch.Count, totalInserted, Math.Max(0, batch.Count - totalInserted));
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static int ResolveCommandTimeout(RuntimeDatabaseConfig cfg) =>
        cfg.SqlServerCommandTimeoutSeconds > 0 ? cfg.SqlServerCommandTimeoutSeconds : 30;
}

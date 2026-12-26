using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteDatabaseInitializer : IDatabaseInitializer
{
    private const string SchemaVersion = "4";

    private static readonly (string ColumnName, string AlterSql)[] DeviceColumnMigrations =
    [
        ("main_eqp_id", "ALTER TABLE devices ADD COLUMN main_eqp_id TEXT NOT NULL DEFAULT '';"),
        ("main_eqp_name", "ALTER TABLE devices ADD COLUMN main_eqp_name TEXT NOT NULL DEFAULT '';"),
        ("default_lot_id", "ALTER TABLE devices ADD COLUMN default_lot_id TEXT NOT NULL DEFAULT '';"),
        ("slice_type", "ALTER TABLE devices ADD COLUMN slice_type TEXT NOT NULL DEFAULT '';"),
        ("trace_type", "ALTER TABLE devices ADD COLUMN trace_type TEXT NOT NULL DEFAULT 'TrackIn';"),
        ("dedup_window_seconds", "ALTER TABLE devices ADD COLUMN dedup_window_seconds INTEGER NOT NULL DEFAULT -1;"),
        ("ignore_no_read", "ALTER TABLE devices ADD COLUMN ignore_no_read INTEGER NOT NULL DEFAULT 0;"),
        ("first_connected_at", "ALTER TABLE devices ADD COLUMN first_connected_at TEXT;"),
        ("last_connected_at", "ALTER TABLE devices ADD COLUMN last_connected_at TEXT;"),
        ("last_disconnected_at", "ALTER TABLE devices ADD COLUMN last_disconnected_at TEXT;")
    ];

    private const string SchemaDdl = """
        CREATE TABLE IF NOT EXISTS devices (
            device_id            TEXT PRIMARY KEY,
            device_name          TEXT NOT NULL,
            network_zone         TEXT NOT NULL DEFAULT '默认区域',
            protocol_key         TEXT NOT NULL DEFAULT 'Generic.TcpClient',
            host                 TEXT NOT NULL,
            port                 INTEGER NOT NULL DEFAULT 4321,
            local_bind_ip        TEXT NOT NULL DEFAULT '',
            is_enabled           INTEGER NOT NULL DEFAULT 1,
            connect_timeout_ms   INTEGER NOT NULL DEFAULT 5000,
            header_prefix        TEXT NOT NULL DEFAULT '',
            tail_delimiter       TEXT NOT NULL DEFAULT '\r\n',
            encoding_name        TEXT NOT NULL DEFAULT 'ASCII',
            no_read_tokens       TEXT NOT NULL DEFAULT 'NoRead',
            ignore_no_read       INTEGER NOT NULL DEFAULT 0,
            frame_timeout_ms     INTEGER NOT NULL DEFAULT 50,
            dedup_window_ms      INTEGER NOT NULL DEFAULT 0,
            dedup_window_seconds INTEGER NOT NULL DEFAULT -1,
            main_eqp_id          TEXT NOT NULL DEFAULT '',
            main_eqp_name        TEXT NOT NULL DEFAULT '',
            default_lot_id       TEXT NOT NULL DEFAULT '',
            slice_type           TEXT NOT NULL DEFAULT '',
            trace_type           TEXT NOT NULL DEFAULT 'TrackIn',
            keepalive_time_ms    INTEGER NOT NULL DEFAULT 15000,
            keepalive_intv_ms    INTEGER NOT NULL DEFAULT 5000,
            max_reconnect_ms     INTEGER NOT NULL DEFAULT 10000,
            remark               TEXT NOT NULL DEFAULT '',
            first_connected_at   TEXT,
            last_connected_at    TEXT,
            last_disconnected_at TEXT,
            created_at           TEXT NOT NULL,
            updated_at           TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_devices_zone ON devices(network_zone);

        CREATE TABLE IF NOT EXISTS barcode_records (
            id                 INTEGER PRIMARY KEY AUTOINCREMENT,
            event_uuid         TEXT NOT NULL UNIQUE,
            device_id          TEXT NOT NULL,
            barcode            TEXT NOT NULL,
            raw_payload        TEXT NOT NULL,
            is_no_read         INTEGER NOT NULL DEFAULT 0,
            received_at        TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_barcode_device_time ON barcode_records(device_id, received_at DESC);
        CREATE INDEX IF NOT EXISTS idx_barcode_code ON barcode_records(barcode);

        CREATE TABLE IF NOT EXISTS device_events (
            id                 INTEGER PRIMARY KEY AUTOINCREMENT,
            device_id          TEXT NOT NULL,
            level              TEXT NOT NULL,
            category           TEXT NOT NULL,
            message            TEXT NOT NULL,
            occurred_at        TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_events_device_time ON device_events(device_id, occurred_at DESC);

        CREATE TABLE IF NOT EXISTS system_settings (
            setting_key        TEXT PRIMARY KEY,
            setting_value      TEXT NOT NULL,
            updated_at         TEXT NOT NULL
        );
        """;

    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ILogger<SqliteDatabaseInitializer> _logger;

    public SqliteDatabaseInitializer(
        IDbConnectionFactory connectionFactory,
        ILogger<SqliteDatabaseInitializer> logger)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Configure auto_vacuum before creating tables so new databases persist INCREMENTAL mode immediately.
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = """
                PRAGMA auto_vacuum = INCREMENTAL;
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var ddlCmd = connection.CreateCommand())
        {
            ddlCmd.CommandText = SchemaDdl;
            await ddlCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureDeviceColumnsAsync(connection, ct).ConfigureAwait(false);

        await using (var versionCmd = connection.CreateCommand())
        {
            versionCmd.CommandText = """
                INSERT INTO system_settings (setting_key, setting_value, updated_at)
                VALUES ('schema_version', @version, @updated_at)
                ON CONFLICT(setting_key) DO UPDATE SET
                    setting_value = excluded.setting_value,
                    updated_at = excluded.updated_at;
                """;
            versionCmd.Parameters.Add(new SqliteParameter("@version", SqliteType.Text) { Value = SchemaVersion });
            versionCmd.Parameters.Add(new SqliteParameter("@updated_at", SqliteType.Text)
            {
                Value = SqliteTimestamp.Format(DateTimeOffset.UtcNow)
            });
            await versionCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        InfrastructureLogMessages.DatabaseInitialized(_logger, _connectionFactory.DatabaseFilePath);
    }

    private async Task EnsureDeviceColumnsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(devices);";
            await using var reader = await infoCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        foreach (var (columnName, alterSql) in DeviceColumnMigrations)
        {
            if (existingColumns.Contains(columnName))
            {
                continue;
            }

            await using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = alterSql;
            await alterCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            InfrastructureLogMessages.DatabaseSchemaColumnAdded(_logger, "devices", columnName);
        }
    }
}

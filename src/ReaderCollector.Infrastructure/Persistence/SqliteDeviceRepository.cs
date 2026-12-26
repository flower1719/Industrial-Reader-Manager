using System.Data.Common;
using Microsoft.Data.Sqlite;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteDeviceRepository : IDeviceRepository
{
    private const string SelectColumns = """
        device_id,
        device_name,
        network_zone,
        protocol_key,
        host,
        port,
        local_bind_ip,
        is_enabled,
        connect_timeout_ms,
        header_prefix,
        tail_delimiter,
        encoding_name,
        no_read_tokens,
        frame_timeout_ms,
        dedup_window_ms,
        dedup_window_seconds,
        main_eqp_id,
        main_eqp_name,
        default_lot_id,
        slice_type,
        trace_type,
        keepalive_time_ms,
        keepalive_intv_ms,
        max_reconnect_ms,
        remark,
        created_at,
        updated_at,
        ignore_no_read
        """;

    private const string InsertSql = """
        INSERT INTO devices (
            device_id,
            device_name,
            network_zone,
            protocol_key,
            host,
            port,
            local_bind_ip,
            is_enabled,
            connect_timeout_ms,
            header_prefix,
            tail_delimiter,
            encoding_name,
            no_read_tokens,
            ignore_no_read,
            frame_timeout_ms,
            dedup_window_ms,
            dedup_window_seconds,
            main_eqp_id,
            main_eqp_name,
            default_lot_id,
            slice_type,
            trace_type,
            keepalive_time_ms,
            keepalive_intv_ms,
            max_reconnect_ms,
            remark,
            created_at,
            updated_at
        ) VALUES (
            @device_id,
            @device_name,
            @network_zone,
            @protocol_key,
            @host,
            @port,
            @local_bind_ip,
            @is_enabled,
            @connect_timeout_ms,
            @header_prefix,
            @tail_delimiter,
            @encoding_name,
            @no_read_tokens,
            @ignore_no_read,
            @frame_timeout_ms,
            @dedup_window_ms,
            @dedup_window_seconds,
            @main_eqp_id,
            @main_eqp_name,
            @default_lot_id,
            @slice_type,
            @trace_type,
            @keepalive_time_ms,
            @keepalive_intv_ms,
            @max_reconnect_ms,
            @remark,
            @created_at,
            @updated_at
        );
        """;

    private const string UpdateSql = """
        UPDATE devices
        SET
            device_name          = @device_name,
            network_zone         = @network_zone,
            protocol_key         = @protocol_key,
            host                 = @host,
            port                 = @port,
            local_bind_ip        = @local_bind_ip,
            is_enabled           = @is_enabled,
            connect_timeout_ms   = @connect_timeout_ms,
            header_prefix        = @header_prefix,
            tail_delimiter       = @tail_delimiter,
            encoding_name        = @encoding_name,
            no_read_tokens       = @no_read_tokens,
            ignore_no_read       = @ignore_no_read,
            frame_timeout_ms     = @frame_timeout_ms,
            dedup_window_ms      = @dedup_window_ms,
            dedup_window_seconds = @dedup_window_seconds,
            main_eqp_id          = @main_eqp_id,
            main_eqp_name        = @main_eqp_name,
            default_lot_id       = @default_lot_id,
            slice_type           = @slice_type,
            trace_type           = @trace_type,
            keepalive_time_ms    = @keepalive_time_ms,
            keepalive_intv_ms    = @keepalive_intv_ms,
            max_reconnect_ms     = @max_reconnect_ms,
            remark               = @remark,
            updated_at           = @updated_at
        WHERE device_id = @device_id;
        """;

    private const string UpsertSql = """
        INSERT INTO devices (
            device_id,
            device_name,
            network_zone,
            protocol_key,
            host,
            port,
            local_bind_ip,
            is_enabled,
            connect_timeout_ms,
            header_prefix,
            tail_delimiter,
            encoding_name,
            no_read_tokens,
            ignore_no_read,
            frame_timeout_ms,
            dedup_window_ms,
            dedup_window_seconds,
            main_eqp_id,
            main_eqp_name,
            default_lot_id,
            slice_type,
            trace_type,
            keepalive_time_ms,
            keepalive_intv_ms,
            max_reconnect_ms,
            remark,
            created_at,
            updated_at
        ) VALUES (
            @device_id,
            @device_name,
            @network_zone,
            @protocol_key,
            @host,
            @port,
            @local_bind_ip,
            @is_enabled,
            @connect_timeout_ms,
            @header_prefix,
            @tail_delimiter,
            @encoding_name,
            @no_read_tokens,
            @ignore_no_read,
            @frame_timeout_ms,
            @dedup_window_ms,
            @dedup_window_seconds,
            @main_eqp_id,
            @main_eqp_name,
            @default_lot_id,
            @slice_type,
            @trace_type,
            @keepalive_time_ms,
            @keepalive_intv_ms,
            @max_reconnect_ms,
            @remark,
            @created_at,
            @updated_at
        )
        ON CONFLICT(device_id) DO UPDATE SET
            device_name          = excluded.device_name,
            network_zone         = excluded.network_zone,
            protocol_key         = excluded.protocol_key,
            host                 = excluded.host,
            port                 = excluded.port,
            local_bind_ip        = excluded.local_bind_ip,
            is_enabled           = excluded.is_enabled,
            connect_timeout_ms   = excluded.connect_timeout_ms,
            header_prefix        = excluded.header_prefix,
            tail_delimiter       = excluded.tail_delimiter,
            encoding_name        = excluded.encoding_name,
            no_read_tokens       = excluded.no_read_tokens,
            ignore_no_read       = excluded.ignore_no_read,
            frame_timeout_ms     = excluded.frame_timeout_ms,
            dedup_window_ms      = excluded.dedup_window_ms,
            dedup_window_seconds = excluded.dedup_window_seconds,
            main_eqp_id          = excluded.main_eqp_id,
            main_eqp_name        = excluded.main_eqp_name,
            default_lot_id       = excluded.default_lot_id,
            slice_type           = excluded.slice_type,
            trace_type           = excluded.trace_type,
            keepalive_time_ms    = excluded.keepalive_time_ms,
            keepalive_intv_ms    = excluded.keepalive_intv_ms,
            max_reconnect_ms     = excluded.max_reconnect_ms,
            remark               = excluded.remark,
            updated_at           = excluded.updated_at;
        """;

    private readonly IDbConnectionFactory _connectionFactory;

    public SqliteDeviceRepository(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<IReadOnlyList<DeviceConfig>> GetAllAsync(CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM devices ORDER BY network_zone ASC, device_id ASC;";

        var results = new List<DeviceConfig>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadDevice(reader));
        }

        return results;
    }

    public async Task<DeviceConfig?> GetByIdAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM devices WHERE device_id = @device_id LIMIT 1;";
        command.Parameters.Add(new SqliteParameter("@device_id", SqliteType.Text) { Value = deviceId });

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return ReadDevice(reader);
        }

        return null;
    }

    public async Task<IReadOnlyDictionary<string, DeviceConnectionTimes>> GetConnectionTimesAsync(
        string? deviceId = null, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT device_id, first_connected_at, last_connected_at, last_disconnected_at FROM devices";
        if (deviceId is not null)
        {
            command.CommandText += " WHERE device_id = @id";
            command.Parameters.AddWithValue("@id", deviceId);
        }

        var results = new Dictionary<string, DeviceConnectionTimes>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results[reader.GetString(0)] = new DeviceConnectionTimes(
                reader.IsDBNull(1) ? null : SqliteTimestamp.Parse(reader.GetString(1)),
                reader.IsDBNull(2) ? null : SqliteTimestamp.Parse(reader.GetString(2)),
                reader.IsDBNull(3) ? null : SqliteTimestamp.Parse(reader.GetString(3)));
        }

        return results;
    }

    public async Task SaveConnectionTimesAsync(
        string deviceId, DateTimeOffset createdAt, DeviceConnectionTimes times, CancellationToken ct = default)
    {
        // A retired client must not write its history to a new device reusing the same ID.
        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE devices SET
                first_connected_at = COALESCE(first_connected_at, @first),
                last_connected_at = CASE WHEN last_connected_at > @connected THEN last_connected_at
                                         ELSE COALESCE(@connected, last_connected_at) END,
                last_disconnected_at = CASE WHEN last_disconnected_at > @lost THEN last_disconnected_at
                                            ELSE COALESCE(@lost, last_disconnected_at) END
            WHERE device_id = @id AND created_at = @created;
            """;
        command.Parameters.AddWithValue("@id", deviceId);
        command.Parameters.AddWithValue("@created", SqliteTimestamp.Format(createdAt));
        command.Parameters.AddWithValue("@first", AsTimestamp(times.FirstConnectedAt));
        command.Parameters.AddWithValue("@connected", AsTimestamp(times.LastConnectedAt));
        command.Parameters.AddWithValue("@lost", AsTimestamp(times.LastDisconnectedAt));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        static object AsTimestamp(DateTimeOffset? value) => value.HasValue ? SqliteTimestamp.Format(value.Value) : DBNull.Value;
    }

    public async Task<bool> ExistsAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM devices WHERE device_id = @device_id LIMIT 1;";
        command.Parameters.Add(new SqliteParameter("@device_id", SqliteType.Text) { Value = deviceId });

        var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return scalar is not null and not DBNull;
    }

    public async Task InsertAsync(DeviceConfig device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = InsertSql;
        var parameters = DeviceParameters.Create(command, includeCreatedAt: true);
        parameters.Bind(device);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(DeviceConfig device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = UpdateSql;
        var parameters = DeviceParameters.Create(command, includeCreatedAt: false);
        parameters.Bind(device);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM devices WHERE device_id = @device_id;";
        command.Parameters.Add(new SqliteParameter("@device_id", SqliteType.Text) { Value = deviceId });

        var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return affected > 0;
    }

    public async Task UpsertManyAsync(IReadOnlyList<DeviceConfig> devices, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (devices.Count == 0)
        {
            return;
        }

        await using var connection = await _connectionFactory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = UpsertSql;
            var parameters = DeviceParameters.Create(command, includeCreatedAt: true);

            for (var i = 0; i < devices.Count; i++)
            {
                parameters.Bind(devices[i]);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static DeviceConfig ReadDevice(DbDataReader reader) => new()
    {
        DeviceId = reader.GetString(0),
        DeviceName = reader.GetString(1),
        NetworkZone = reader.GetString(2),
        ProtocolKey = reader.GetString(3),
        Host = reader.GetString(4),
        Port = reader.GetInt32(5),
        LocalBindIp = reader.GetString(6),
        IsEnabled = reader.GetInt32(7) != 0,
        ConnectTimeoutMs = reader.GetInt32(8),
        HeaderPrefix = reader.GetString(9),
        TailDelimiter = reader.GetString(10),
        EncodingName = reader.GetString(11),
        NoReadTokens = reader.GetString(12),
        FrameTimeoutMs = reader.GetInt32(13),
        DedupWindowMs = reader.GetInt32(14),
        DedupWindowSeconds = reader.GetInt32(15),
        MainEqpId = reader.GetString(16),
        MainEqpName = reader.GetString(17),
        DefaultLotId = reader.GetString(18),
        SliceType = reader.GetString(19),
        TraceType = reader.GetString(20),
        KeepAliveTimeMs = reader.GetInt32(21),
        KeepAliveIntervalMs = reader.GetInt32(22),
        MaxReconnectDelayMs = reader.GetInt32(23),
        Remark = reader.GetString(24),
        CreatedAt = SqliteTimestamp.Parse(reader.GetString(25)),
        UpdatedAt = SqliteTimestamp.Parse(reader.GetString(26)),
        IgnoreNoRead = reader.GetInt32(27) != 0
    };

    private sealed class DeviceParameters
    {
        private readonly SqliteParameter _deviceId;
        private readonly SqliteParameter _deviceName;
        private readonly SqliteParameter _networkZone;
        private readonly SqliteParameter _protocolKey;
        private readonly SqliteParameter _host;
        private readonly SqliteParameter _port;
        private readonly SqliteParameter _localBindIp;
        private readonly SqliteParameter _isEnabled;
        private readonly SqliteParameter _connectTimeoutMs;
        private readonly SqliteParameter _headerPrefix;
        private readonly SqliteParameter _tailDelimiter;
        private readonly SqliteParameter _encodingName;
        private readonly SqliteParameter _noReadTokens;
        private readonly SqliteParameter _ignoreNoRead;
        private readonly SqliteParameter _frameTimeoutMs;
        private readonly SqliteParameter _dedupWindowMs;
        private readonly SqliteParameter _dedupWindowSeconds;
        private readonly SqliteParameter _mainEqpId;
        private readonly SqliteParameter _mainEqpName;
        private readonly SqliteParameter _defaultLotId;
        private readonly SqliteParameter _sliceType;
        private readonly SqliteParameter _traceType;
        private readonly SqliteParameter _keepAliveTimeMs;
        private readonly SqliteParameter _keepAliveIntervalMs;
        private readonly SqliteParameter _maxReconnectDelayMs;
        private readonly SqliteParameter _remark;
        private readonly SqliteParameter? _createdAt;
        private readonly SqliteParameter _updatedAt;

        private DeviceParameters(SqliteCommand command, bool includeCreatedAt)
        {
            _deviceId = Add(command, "@device_id", SqliteType.Text);
            _deviceName = Add(command, "@device_name", SqliteType.Text);
            _networkZone = Add(command, "@network_zone", SqliteType.Text);
            _protocolKey = Add(command, "@protocol_key", SqliteType.Text);
            _host = Add(command, "@host", SqliteType.Text);
            _port = Add(command, "@port", SqliteType.Integer);
            _localBindIp = Add(command, "@local_bind_ip", SqliteType.Text);
            _isEnabled = Add(command, "@is_enabled", SqliteType.Integer);
            _connectTimeoutMs = Add(command, "@connect_timeout_ms", SqliteType.Integer);
            _headerPrefix = Add(command, "@header_prefix", SqliteType.Text);
            _tailDelimiter = Add(command, "@tail_delimiter", SqliteType.Text);
            _encodingName = Add(command, "@encoding_name", SqliteType.Text);
            _noReadTokens = Add(command, "@no_read_tokens", SqliteType.Text);
            _ignoreNoRead = Add(command, "@ignore_no_read", SqliteType.Integer);
            _frameTimeoutMs = Add(command, "@frame_timeout_ms", SqliteType.Integer);
            _dedupWindowMs = Add(command, "@dedup_window_ms", SqliteType.Integer);
            _dedupWindowSeconds = Add(command, "@dedup_window_seconds", SqliteType.Integer);
            _mainEqpId = Add(command, "@main_eqp_id", SqliteType.Text);
            _mainEqpName = Add(command, "@main_eqp_name", SqliteType.Text);
            _defaultLotId = Add(command, "@default_lot_id", SqliteType.Text);
            _sliceType = Add(command, "@slice_type", SqliteType.Text);
            _traceType = Add(command, "@trace_type", SqliteType.Text);
            _keepAliveTimeMs = Add(command, "@keepalive_time_ms", SqliteType.Integer);
            _keepAliveIntervalMs = Add(command, "@keepalive_intv_ms", SqliteType.Integer);
            _maxReconnectDelayMs = Add(command, "@max_reconnect_ms", SqliteType.Integer);
            _remark = Add(command, "@remark", SqliteType.Text);
            _createdAt = includeCreatedAt ? Add(command, "@created_at", SqliteType.Text) : null;
            _updatedAt = Add(command, "@updated_at", SqliteType.Text);
        }

        public static DeviceParameters Create(SqliteCommand command, bool includeCreatedAt) =>
            new(command, includeCreatedAt);

        public void Bind(DeviceConfig device)
        {
            var now = DateTimeOffset.UtcNow;
            var createdAt = device.CreatedAt == default ? now : device.CreatedAt;
            var updatedAt = device.UpdatedAt == default ? now : device.UpdatedAt;

            _deviceId.Value = device.DeviceId ?? string.Empty;
            _deviceName.Value = device.DeviceName ?? string.Empty;
            _networkZone.Value = string.IsNullOrWhiteSpace(device.NetworkZone) ? "默认区域" : device.NetworkZone;
            _protocolKey.Value = device.ProtocolKey ?? string.Empty;
            _host.Value = device.Host ?? string.Empty;
            _port.Value = device.Port;
            _localBindIp.Value = device.LocalBindIp ?? string.Empty;
            _isEnabled.Value = device.IsEnabled ? 1 : 0;
            _connectTimeoutMs.Value = device.ConnectTimeoutMs;
            _headerPrefix.Value = device.HeaderPrefix ?? string.Empty;
            _tailDelimiter.Value = device.TailDelimiter ?? string.Empty;
            _encodingName.Value = device.EncodingName ?? "ASCII";
            _noReadTokens.Value = device.NoReadTokens ?? string.Empty;
            _ignoreNoRead.Value = device.IgnoreNoRead ? 1 : 0;
            _frameTimeoutMs.Value = device.FrameTimeoutMs;
            _dedupWindowMs.Value = device.DedupWindowMs;
            _dedupWindowSeconds.Value = device.DedupWindowSeconds;
            _mainEqpId.Value = device.MainEqpId ?? string.Empty;
            _mainEqpName.Value = device.MainEqpName ?? string.Empty;
            _defaultLotId.Value = device.DefaultLotId ?? string.Empty;
            _sliceType.Value = device.SliceType ?? string.Empty;
            _traceType.Value = device.TraceType ?? string.Empty;
            _keepAliveTimeMs.Value = device.KeepAliveTimeMs;
            _keepAliveIntervalMs.Value = device.KeepAliveIntervalMs;
            _maxReconnectDelayMs.Value = device.MaxReconnectDelayMs;
            _remark.Value = device.Remark ?? string.Empty;
            if (_createdAt is not null)
            {
                _createdAt.Value = SqliteTimestamp.Format(createdAt);
            }

            _updatedAt.Value = SqliteTimestamp.Format(updatedAt);
        }

        private static SqliteParameter Add(SqliteCommand command, string name, SqliteType type)
        {
            var parameter = new SqliteParameter(name, type);
            command.Parameters.Add(parameter);
            return parameter;
        }
    }
}

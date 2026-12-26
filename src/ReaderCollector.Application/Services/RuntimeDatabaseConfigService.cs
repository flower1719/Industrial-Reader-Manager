using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed partial class RuntimeDatabaseConfigService : IRuntimeDatabaseConfigService, IDisposable
{
    private readonly IOptions<CollectorOptions> _collectorOptions;
    private readonly ILogger<RuntimeDatabaseConfigService> _logger;
    private readonly IDatabaseConfigStore? _configStore;
    private readonly ILogQueryService? _logQueryService;
    private readonly IServiceProvider? _serviceProvider;
    private readonly SemaphoreSlim _updateGate = new(1, 1);

    private volatile RuntimeDatabaseConfig _current;

    public RuntimeDatabaseConfigService(
        IOptions<CollectorOptions> collectorOptions,
        IOptions<SqlServerSinkOptions> sqlServerOptions,
        ILogger<RuntimeDatabaseConfigService> logger,
        IDatabaseConfigStore? configStore = null,
        ILogQueryService? logQueryService = null,
        IServiceProvider? serviceProvider = null)
    {
        _collectorOptions = collectorOptions ?? throw new ArgumentNullException(nameof(collectorOptions));
        ArgumentNullException.ThrowIfNull(sqlServerOptions);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configStore = configStore;
        _logQueryService = logQueryService;
        _serviceProvider = serviceProvider;

        _current = RuntimeDatabaseConfig.FromInitialOptions(_collectorOptions.Value, sqlServerOptions.Value);
    }

    public RuntimeDatabaseConfig Current => _current;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_configStore is null)
        {
            return;
        }

        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var persisted = await _configStore.LoadAsync(ct).ConfigureAwait(false);
            if (persisted is not null)
            {
                _current = persisted;
                ApplicationLogMessages.RuntimeDatabaseConfigLoaded(
                    _logger,
                    persisted.SqlServerEnabled,
                    persisted.SqlServerTableName,
                    persisted.GlobalIngestDedupWindowSeconds);
            }
        }
        finally
        {
            _updateGate.Release();
        }
    }

    public DatabaseConfigView GetCurrentView()
    {
        string sqlitePath;
        double sqliteSizeMb;

        if (_configStore is not null)
        {
            (sqlitePath, sqliteSizeMb) = _configStore.GetSqliteFileInfo();
        }
        else
        {
            sqlitePath = _collectorOptions.Value.GetDatabaseFilePath();
            sqliteSizeMb = File.Exists(sqlitePath)
                ? new FileInfo(sqlitePath).Length / (1024.0 * 1024.0)
                : 0.0;
        }

        return _current.ToView(sqlitePath, sqliteSizeMb, "WAL");
    }

    public RuntimeDatabaseConfig BuildDraftForTest(DatabaseConfigUpdateModel? draft)
    {
        if (draft is null)
        {
            return _current;
        }

        return MergeAndValidate(_current, draft, requireConnectionWhenEnabled: false);
    }

    public async Task<DatabaseConfigView> UpdateAsync(
        DatabaseConfigUpdateModel update,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var normalizedOperatorIp = string.IsNullOrWhiteSpace(operatorIp) ? "system" : operatorIp.Trim();

        RuntimeDatabaseConfig nextConfig;
        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            nextConfig = MergeAndValidate(_current, update, requireConnectionWhenEnabled: true) with
            {
                UpdatedAt = DateTimeOffset.UtcNow
            };

            if (_configStore is not null)
            {
                await _configStore.SaveAsync(nextConfig, ct).ConfigureAwait(false);
            }

            _current = nextConfig;
        }
        finally
        {
            _updateGate.Release();
        }

        ApplicationLogMessages.RuntimeDatabaseConfigUpdated(
            _logger,
            normalizedOperatorIp,
            nextConfig.SqlServerEnabled,
            nextConfig.SqlServerTableName,
            nextConfig.SqlServerBulkWriteMode,
            nextConfig.GlobalIngestDedupWindowSeconds);

        if (nextConfig.SqlServerEnabled && nextConfig.SqlServerAutoCreateTableIfNotExists)
        {
            var sink = _serviceProvider?.GetService<IExternalTraceSink>();
            if (sink is not null)
            {
                try
                {
                    await sink.EnsureSchemaAsync(ct).ConfigureAwait(false);
                    ApplicationLogMessages.SqlServerSchemaEnsured(_logger);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ApplicationLogMessages.SqlServerSchemaBootstrapFailed(_logger, ex);
                }
            }
        }

        if (_logQueryService is not null)
        {
            await _logQueryService.RecordAuditAsync(
                $"操作员({normalizedOperatorIp})更新数据库与去重配置，SQLServer={(nextConfig.SqlServerEnabled ? "启用" : "停用")}，目标表={nextConfig.SqlServerTableName}，写入模式={nextConfig.SqlServerBulkWriteMode}，批大小={nextConfig.SqlServerBatchSize}，攒批窗口={nextConfig.SqlServerBatchFlushIntervalMs}ms，" +
                $"全局去重={nextConfig.GlobalIngestDedupWindowSeconds / 60m:0.####} 分钟，SQL 去重覆盖={nextConfig.SqlServerDedupWindowSeconds / 60m:0.####} 分钟，库内查重={(nextConfig.SqlServerEnableDatabaseDedupCheck ? "开启" : "关闭")}，" +
                $"本地明细保留={nextConfig.SqliteRetentionDays}天，日志保留={nextConfig.LogRetentionDays}天。",
                EventLogLevels.Info,
                "SYSTEM",
                EventLogCategories.Audit,
                ct).ConfigureAwait(false);
        }

        return GetCurrentView();
    }

    public void Dispose()
    {
        _updateGate.Dispose();
    }

    private static RuntimeDatabaseConfig MergeAndValidate(
        RuntimeDatabaseConfig baseline,
        DatabaseConfigUpdateModel update,
        bool requireConnectionWhenEnabled)
    {
        var host = (update.SqlServerHost ?? string.Empty).Trim();
        if (host.Length > 256)
        {
            throw new DatabaseValidationException("SQL Server 服务器地址长度不能超过 256 个字符。");
        }

        var database = (update.SqlServerDatabase ?? string.Empty).Trim();
        if (database.Length > 128)
        {
            throw new DatabaseValidationException("SQL Server 数据库名长度不能超过 128 个字符。");
        }

        var userId = (update.SqlServerUserId ?? string.Empty).Trim();
        if (userId.Length > 128)
        {
            throw new DatabaseValidationException("SQL Server 用户名长度不能超过 128 个字符。");
        }

        string password;
        if (update.ClearSqlServerPassword)
        {
            password = string.Empty;
        }
        else if (!string.IsNullOrEmpty(update.SqlServerPassword))
        {
            if (update.SqlServerPassword.Length > 256)
            {
                throw new DatabaseValidationException("SQL Server 密码长度不能超过 256 个字符。");
            }

            password = update.SqlServerPassword;
        }
        else
        {
            password = baseline.SqlServerPassword;
        }

        string customConn;
        if (update.ClearCustomConnectionString)
        {
            customConn = string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(update.SqlServerCustomConnectionString))
        {
            var trimmedConn = update.SqlServerCustomConnectionString.Trim();
            if (trimmedConn.Length > 2048)
            {
                throw new DatabaseValidationException("自定义连接字符串长度不能超过 2048 个字符。");
            }

            customConn = trimmedConn;
        }
        else
        {
            customConn = baseline.SqlServerCustomConnectionString;
        }

        var encrypt = NormalizeAndValidateEncrypt(update.SqlServerEncrypt);

        var tableName = string.IsNullOrWhiteSpace(update.SqlServerTableName)
            ? baseline.SqlServerTableName
            : update.SqlServerTableName.Trim();
        if (string.IsNullOrWhiteSpace(tableName) || !TableNameRegex().IsMatch(tableName))
        {
            throw new DatabaseValidationException(
                "SQL Server 目标表名格式非法，仅允许如 dbo.PANEL_TRACE 或 [dbo].[PANEL_TRACE] 的安全标识符。");
        }

        var bulkMode = NormalizeAndValidateBulkMode(update.SqlServerBulkWriteMode);

        if (update.SqlServerBatchSize < 1 || update.SqlServerBatchSize > 2000)
        {
            throw new DatabaseValidationException("SQL Server 批量写入大小(SqlServerBatchSize)必须在 1 到 2000 之间。");
        }

        if (update.SqlServerBatchFlushIntervalMs < 50 || update.SqlServerBatchFlushIntervalMs > 60000)
        {
            throw new DatabaseValidationException("SQL Server 攒批刷新窗口(SqlServerBatchFlushIntervalMs)必须在 50 到 60000 毫秒之间。");
        }

        if (update.SqlServerCommandTimeoutSeconds < 5 || update.SqlServerCommandTimeoutSeconds > 300)
        {
            throw new DatabaseValidationException("SQL Server 命令超时时间(SqlServerCommandTimeoutSeconds)必须在 5 到 300 秒之间。");
        }

        if (update.SqlServerDedupWindowSeconds < 0 || update.SqlServerDedupWindowSeconds > 86400)
        {
            throw new DatabaseValidationException("SQL Server 查重时间窗(SqlServerDedupWindowSeconds)必须在 0 到 86400 秒之间。");
        }

        if (update.GlobalIngestDedupWindowSeconds < 0 || update.GlobalIngestDedupWindowSeconds > 86400)
        {
            throw new DatabaseValidationException("全局入库去重时间窗(GlobalIngestDedupWindowSeconds)必须在 0 到 86400 秒之间。");
        }

        if (update.SqliteRetentionDays < 1 || update.SqliteRetentionDays > 3650)
        {
            throw new DatabaseValidationException("本地 SQLite 数据保留天数(SqliteRetentionDays)必须在 1 到 3650 天之间。");
        }

        if (update.LogRetentionDays < 1 || update.LogRetentionDays > 365)
        {
            throw new DatabaseValidationException("本地日志文件保留天数(LogRetentionDays)必须在 1 到 365 天之间。");
        }

        var candidate = new RuntimeDatabaseConfig
        {
            SqlServerEnabled = update.SqlServerEnabled,
            SqlServerHost = host,
            SqlServerDatabase = database,
            SqlServerUserId = userId,
            SqlServerPassword = password,
            SqlServerTrustServerCertificate = update.SqlServerTrustServerCertificate,
            SqlServerEncrypt = encrypt,
            SqlServerCustomConnectionString = customConn,
            SqlServerTableName = tableName,
            SqlServerBulkWriteMode = bulkMode,
            SqlServerBatchSize = update.SqlServerBatchSize,
            SqlServerBatchFlushIntervalMs = update.SqlServerBatchFlushIntervalMs,
            SqlServerCommandTimeoutSeconds = update.SqlServerCommandTimeoutSeconds,
            SqlServerEnableDatabaseDedupCheck = update.SqlServerEnableDatabaseDedupCheck,
            SqlServerDedupWindowSeconds = update.SqlServerDedupWindowSeconds,
            SqlServerSkipNoRead = update.SqlServerSkipNoRead,
            SqlServerUseUtcDateTime = update.SqlServerUseUtcDateTime,
            SqlServerAutoCreateTableIfNotExists = update.SqlServerAutoCreateTableIfNotExists,
            GlobalIngestDedupWindowSeconds = update.GlobalIngestDedupWindowSeconds,
            SqliteRetentionDays = update.SqliteRetentionDays,
            LogRetentionDays = update.LogRetentionDays,
            UpdatedAt = baseline.UpdatedAt
        };

        if (requireConnectionWhenEnabled && candidate.SqlServerEnabled && !candidate.HasEffectiveConnection)
        {
            throw new DatabaseValidationException("启用 SQL Server 批量入库时，必须填写服务器地址或自定义连接字符串。");
        }

        return candidate;
    }

    private static string NormalizeAndValidateBulkMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return "SqlBulkCopy";
        }

        var trimmed = mode.Trim();
        if (trimmed.Equals("SqlBulkCopy", StringComparison.OrdinalIgnoreCase))
        {
            return "SqlBulkCopy";
        }

        if (trimmed.Equals("MultiRowInsert", StringComparison.OrdinalIgnoreCase))
        {
            return "MultiRowInsert";
        }

        throw new DatabaseValidationException(
            $"不支持的 SQL Server 批量写入模式 '{trimmed}'，仅支持 SqlBulkCopy 或 MultiRowInsert。");
    }

    private static string NormalizeAndValidateEncrypt(string? encrypt)
    {
        if (string.IsNullOrWhiteSpace(encrypt))
        {
            return "Optional";
        }

        var trimmed = encrypt.Trim();
        if (trimmed.Equals("Optional", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("False", StringComparison.OrdinalIgnoreCase))
        {
            return "Optional";
        }

        if (trimmed.Equals("Mandatory", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("True", StringComparison.OrdinalIgnoreCase))
        {
            return "Mandatory";
        }

        if (trimmed.Equals("Strict", StringComparison.OrdinalIgnoreCase))
        {
            return "Strict";
        }

        throw new DatabaseValidationException(
            $"不支持的加密选项 '{trimmed}'，仅支持 Optional、Mandatory 或 Strict。");
    }

    [GeneratedRegex(@"^(\[?[A-Za-z_][A-Za-z0-9_]*\]?\.)?\[?[A-Za-z_][A-Za-z0-9_]*\]?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableNameRegex();
}

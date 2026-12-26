using System.Text;
using ReaderCollector.Application.Options;

namespace ReaderCollector.Application.Models;

public sealed class DatabaseValidationException : Exception
{
    public DatabaseValidationException(string message) : base(message)
    {
    }
}

public sealed record FallbackReplayResult(
    int SqliteReplayed,
    long SqliteRemaining,
    int SqlServerReplayed,
    long SqlServerRemaining);

public sealed record RuntimeDatabaseConfig
{
    public bool SqlServerEnabled { get; init; }
    public string SqlServerHost { get; init; } = string.Empty;
    public string SqlServerDatabase { get; init; } = string.Empty;
    public string SqlServerUserId { get; init; } = string.Empty;
    public string SqlServerPassword { get; init; } = string.Empty;
    public bool SqlServerTrustServerCertificate { get; init; } = true;
    public string SqlServerEncrypt { get; init; } = "Optional";
    public string SqlServerCustomConnectionString { get; init; } = string.Empty;
    public string SqlServerTableName { get; init; } = "dbo.PANEL_TRACE";
    public string SqlServerBulkWriteMode { get; init; } = "SqlBulkCopy";
    public int SqlServerBatchSize { get; init; } = 100;
    public int SqlServerBatchFlushIntervalMs { get; init; } = 500;
    public int SqlServerCommandTimeoutSeconds { get; init; } = 30;
    public bool SqlServerEnableDatabaseDedupCheck { get; init; } = true;
    public int SqlServerDedupWindowSeconds { get; init; }
    public bool SqlServerSkipNoRead { get; init; } = true;
    public bool SqlServerUseUtcDateTime { get; init; }
    public bool SqlServerAutoCreateTableIfNotExists { get; init; }
    public int GlobalIngestDedupWindowSeconds { get; init; }
    public int SqliteRetentionDays { get; init; } = 90;
    public int LogRetentionDays { get; init; } = 30;
    public DateTimeOffset UpdatedAt { get; init; }

    public bool HasEffectiveConnection => !string.IsNullOrWhiteSpace(BuildEffectiveConnectionString());

    public string BuildEffectiveConnectionString()
    {
        if (!string.IsNullOrWhiteSpace(SqlServerCustomConnectionString))
        {
            return SqlServerCustomConnectionString.Trim();
        }

        var host = (SqlServerHost ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(host))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(192);
        AppendPair(sb, "Server", host);

        var database = (SqlServerDatabase ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(database))
        {
            AppendPair(sb, "Database", database);
        }

        var userId = (SqlServerUserId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(userId))
        {
            AppendPair(sb, "User Id", userId);
            AppendPair(sb, "Password", SqlServerPassword ?? string.Empty);
        }
        else if (string.IsNullOrEmpty(SqlServerPassword))
        {
            AppendPair(sb, "Integrated Security", "True");
        }

        AppendPair(sb, "TrustServerCertificate", SqlServerTrustServerCertificate ? "True" : "False");

        var encrypt = string.IsNullOrWhiteSpace(SqlServerEncrypt) ? "Optional" : SqlServerEncrypt.Trim();
        AppendPair(sb, "Encrypt", encrypt);

        return sb.ToString();
    }

    public DatabaseConfigView ToView(string sqlitePath, double sqliteSizeMb, string journalMode = "WAL") => new()
    {
        SqlServerEnabled = SqlServerEnabled,
        SqlServerHost = SqlServerHost,
        SqlServerDatabase = SqlServerDatabase,
        SqlServerUserId = SqlServerUserId,
        SqlServerHasPassword = !string.IsNullOrEmpty(SqlServerPassword),
        SqlServerTrustServerCertificate = SqlServerTrustServerCertificate,
        SqlServerEncrypt = string.IsNullOrWhiteSpace(SqlServerEncrypt) ? "Optional" : SqlServerEncrypt,
        SqlServerUsingCustomConnectionString = !string.IsNullOrWhiteSpace(SqlServerCustomConnectionString),
        SqlServerTableName = SqlServerTableName,
        SqlServerBulkWriteMode = SqlServerBulkWriteMode,
        SqlServerBatchSize = SqlServerBatchSize,
        SqlServerBatchFlushIntervalMs = SqlServerBatchFlushIntervalMs,
        SqlServerCommandTimeoutSeconds = SqlServerCommandTimeoutSeconds,
        SqlServerEnableDatabaseDedupCheck = SqlServerEnableDatabaseDedupCheck,
        SqlServerDedupWindowSeconds = SqlServerDedupWindowSeconds,
        SqlServerSkipNoRead = SqlServerSkipNoRead,
        SqlServerUseUtcDateTime = SqlServerUseUtcDateTime,
        SqlServerAutoCreateTableIfNotExists = SqlServerAutoCreateTableIfNotExists,
        GlobalIngestDedupWindowSeconds = GlobalIngestDedupWindowSeconds,
        SqliteRetentionDays = SqliteRetentionDays,
        LogRetentionDays = LogRetentionDays,
        SqliteDatabasePath = sqlitePath,
        SqliteDatabaseSizeMb = Math.Round(Math.Max(0, sqliteSizeMb), 2),
        SqliteJournalMode = journalMode,
        UpdatedAt = UpdatedAt
    };

    public static RuntimeDatabaseConfig FromInitialOptions(CollectorOptions collector, SqlServerSinkOptions sql)
    {
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(sql);

        var parsed = ParseConnectionString(sql.ConnectionString);
        var bulkMode = string.Equals(sql.BulkWriteMode?.Trim(), "MultiRowInsert", StringComparison.OrdinalIgnoreCase)
            ? "MultiRowInsert"
            : "SqlBulkCopy";

        return new RuntimeDatabaseConfig
        {
            SqlServerEnabled = sql.Enabled,
            SqlServerHost = parsed.Host,
            SqlServerDatabase = parsed.Database,
            SqlServerUserId = parsed.UserId,
            SqlServerPassword = parsed.Password,
            SqlServerTrustServerCertificate = parsed.TrustServerCertificate,
            SqlServerEncrypt = parsed.Encrypt,
            SqlServerCustomConnectionString = parsed.HasExoticKeys
                ? (sql.ConnectionString ?? string.Empty).Trim()
                : string.Empty,
            SqlServerTableName = string.IsNullOrWhiteSpace(sql.TableName) ? "dbo.PANEL_TRACE" : sql.TableName.Trim(),
            SqlServerBulkWriteMode = bulkMode,
            SqlServerBatchSize = sql.BatchSize > 0 ? sql.BatchSize : 100,
            SqlServerBatchFlushIntervalMs = sql.BatchFlushIntervalMs > 0 ? sql.BatchFlushIntervalMs : 500,
            SqlServerCommandTimeoutSeconds = sql.CommandTimeoutSeconds > 0 ? sql.CommandTimeoutSeconds : 30,
            SqlServerEnableDatabaseDedupCheck = sql.EnableDatabaseDedupCheck,
            SqlServerDedupWindowSeconds = Math.Max(0, sql.DedupWindowSeconds),
            SqlServerSkipNoRead = sql.SkipNoRead,
            SqlServerUseUtcDateTime = sql.UseUtcDateTime,
            SqlServerAutoCreateTableIfNotExists = sql.AutoCreateTableIfNotExists,
            GlobalIngestDedupWindowSeconds = Math.Max(0, collector.IngestDedupWindowSeconds),
            SqliteRetentionDays = collector.DbRetentionDays > 0 ? collector.DbRetentionDays : 90,
            LogRetentionDays = collector.LogRetentionDays > 0 ? collector.LogRetentionDays : 30,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static void AppendPair(StringBuilder sb, string key, string value)
    {
        sb.Append(key);
        sb.Append('=');
        if (NeedsQuoting(value))
        {
            sb.Append('"');
            sb.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal));
            sb.Append('"');
        }
        else
        {
            sb.Append(value);
        }

        sb.Append(';');
    }

    private static bool NeedsQuoting(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            return true;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is ';' or '\'' or '"')
            {
                return true;
            }
        }

        return false;
    }

    private static ParsedConnectionParts ParseConnectionString(string? connectionString)
    {
        var host = string.Empty;
        var database = string.Empty;
        var userId = string.Empty;
        var password = string.Empty;
        var trustServerCertificate = true;
        var encrypt = "Optional";
        var hasExoticKeys = false;

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new ParsedConnectionParts(host, database, userId, password, trustServerCertificate, encrypt, hasExoticKeys);
        }

        var span = connectionString.AsSpan();
        var index = 0;
        while (index < span.Length)
        {
            while (index < span.Length && (span[index] == ';' || char.IsWhiteSpace(span[index])))
            {
                index++;
            }

            if (index >= span.Length)
            {
                break;
            }

            var keyStart = index;
            while (index < span.Length && span[index] != '=' && span[index] != ';')
            {
                index++;
            }

            var rawKey = span.Slice(keyStart, index - keyStart).Trim();
            if (index >= span.Length || span[index] == ';')
            {
                if (!rawKey.IsEmpty)
                {
                    hasExoticKeys = true;
                }

                index++;
                continue;
            }

            // Skip '='
            index++;
            while (index < span.Length && char.IsWhiteSpace(span[index]))
            {
                index++;
            }

            string value;
            if (index < span.Length && (span[index] == '"' || span[index] == '\''))
            {
                var quote = span[index++];
                var valueBuilder = new StringBuilder();
                while (index < span.Length)
                {
                    if (span[index] == quote)
                    {
                        if (index + 1 < span.Length && span[index + 1] == quote)
                        {
                            valueBuilder.Append(quote);
                            index += 2;
                            continue;
                        }

                        index++;
                        break;
                    }

                    valueBuilder.Append(span[index++]);
                }

                while (index < span.Length && span[index] != ';')
                {
                    index++;
                }

                value = valueBuilder.ToString();
            }
            else
            {
                var valueStart = index;
                while (index < span.Length && span[index] != ';')
                {
                    index++;
                }

                value = span.Slice(valueStart, index - valueStart).Trim().ToString();
            }

            if (index < span.Length && span[index] == ';')
            {
                index++;
            }

            var key = rawKey.ToString();
            if (key.Equals("Server", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Data Source", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Address", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Addr", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Network Address", StringComparison.OrdinalIgnoreCase))
            {
                host = value;
            }
            else if (key.Equals("Database", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("Initial Catalog", StringComparison.OrdinalIgnoreCase))
            {
                database = value;
            }
            else if (key.Equals("User Id", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("UID", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("User", StringComparison.OrdinalIgnoreCase))
            {
                userId = value;
            }
            else if (key.Equals("Password", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                password = value;
            }
            else if (key.Equals("TrustServerCertificate", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("Trust Server Certificate", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseBoolValue(value, out var parsedTrust))
                {
                    trustServerCertificate = parsedTrust;
                }
                else
                {
                    hasExoticKeys = true;
                }
            }
            else if (key.Equals("Encrypt", StringComparison.OrdinalIgnoreCase))
            {
                encrypt = NormalizeEncryptValue(value, out var recognized);
                if (!recognized)
                {
                    hasExoticKeys = true;
                }
            }
            else
            {
                hasExoticKeys = true;
            }
        }

        return new ParsedConnectionParts(host, database, userId, password, trustServerCertificate, encrypt, hasExoticKeys);
    }

    private static bool TryParseBoolValue(string value, out bool result)
    {
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("1", StringComparison.Ordinal))
        {
            result = true;
            return true;
        }

        if (value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("0", StringComparison.Ordinal))
        {
            result = false;
            return true;
        }

        result = false;
        return false;
    }

    private static string NormalizeEncryptValue(string value, out bool recognized)
    {
        if (value.Equals("Optional", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("False", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("No", StringComparison.OrdinalIgnoreCase))
        {
            recognized = true;
            return "Optional";
        }

        if (value.Equals("Mandatory", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("True", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Yes", StringComparison.OrdinalIgnoreCase))
        {
            recognized = true;
            return "Mandatory";
        }

        if (value.Equals("Strict", StringComparison.OrdinalIgnoreCase))
        {
            recognized = true;
            return "Strict";
        }

        recognized = false;
        return "Optional";
    }

    private readonly record struct ParsedConnectionParts(
        string Host,
        string Database,
        string UserId,
        string Password,
        bool TrustServerCertificate,
        string Encrypt,
        bool HasExoticKeys);
}

public sealed record DatabaseConfigView
{
    public bool SqlServerEnabled { get; init; }
    public string SqlServerHost { get; init; } = string.Empty;
    public string SqlServerDatabase { get; init; } = string.Empty;
    public string SqlServerUserId { get; init; } = string.Empty;
    public bool SqlServerHasPassword { get; init; }
    public bool SqlServerTrustServerCertificate { get; init; } = true;
    public string SqlServerEncrypt { get; init; } = "Optional";
    public bool SqlServerUsingCustomConnectionString { get; init; }
    public string SqlServerTableName { get; init; } = "dbo.PANEL_TRACE";
    public string SqlServerBulkWriteMode { get; init; } = "SqlBulkCopy";
    public int SqlServerBatchSize { get; init; } = 100;
    public int SqlServerBatchFlushIntervalMs { get; init; } = 500;
    public int SqlServerCommandTimeoutSeconds { get; init; } = 30;
    public bool SqlServerEnableDatabaseDedupCheck { get; init; } = true;
    public int SqlServerDedupWindowSeconds { get; init; }
    public bool SqlServerSkipNoRead { get; init; } = true;
    public bool SqlServerUseUtcDateTime { get; init; }
    public bool SqlServerAutoCreateTableIfNotExists { get; init; }
    public int GlobalIngestDedupWindowSeconds { get; init; }
    public int SqliteRetentionDays { get; init; } = 90;
    public int LogRetentionDays { get; init; } = 30;
    public string SqliteDatabasePath { get; init; } = string.Empty;
    public double SqliteDatabaseSizeMb { get; init; }
    public string SqliteJournalMode { get; init; } = "WAL";
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record DatabaseConfigUpdateModel
{
    public bool SqlServerEnabled { get; init; }
    public string? SqlServerHost { get; init; }
    public string? SqlServerDatabase { get; init; }
    public string? SqlServerUserId { get; init; }
    public string? SqlServerPassword { get; init; }
    public bool ClearSqlServerPassword { get; init; }
    public bool SqlServerTrustServerCertificate { get; init; } = true;
    public string? SqlServerEncrypt { get; init; }
    public string? SqlServerCustomConnectionString { get; init; }
    public bool ClearCustomConnectionString { get; init; }
    public string? SqlServerTableName { get; init; }
    public string? SqlServerBulkWriteMode { get; init; }
    public int SqlServerBatchSize { get; init; } = 100;
    public int SqlServerBatchFlushIntervalMs { get; init; } = 500;
    public int SqlServerCommandTimeoutSeconds { get; init; } = 30;
    public bool SqlServerEnableDatabaseDedupCheck { get; init; } = true;
    public int SqlServerDedupWindowSeconds { get; init; }
    public bool SqlServerSkipNoRead { get; init; } = true;
    public bool SqlServerUseUtcDateTime { get; init; }
    public bool SqlServerAutoCreateTableIfNotExists { get; init; }
    public int GlobalIngestDedupWindowSeconds { get; init; }
    public int SqliteRetentionDays { get; init; } = 90;
    public int LogRetentionDays { get; init; } = 30;
}

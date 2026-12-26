using System.Text.RegularExpressions;

namespace ReaderCollector.Infrastructure.SqlServer;

public static partial class SqlTableNameValidator
{
    private const int MaxIdentifierLength = 128;

    public static string ValidateAndQuote(string? tableName) =>
        ParseAndValidate(tableName).QuotedName;

    public static (string Schema, string Table, string QuotedName) ParseAndValidate(string? tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("SQL Server target table name cannot be empty.", nameof(tableName));
        }

        var trimmed = tableName.Trim();
        if (!TableNamePattern().IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"Invalid SQL Server table name '{trimmed}'. Only [schema].[table] or table names with ASCII letters, digits, and underscores are allowed.",
                nameof(tableName));
        }

        var dotIndex = trimmed.IndexOf('.');
        string schema;
        string table;

        if (dotIndex < 0)
        {
            schema = "dbo";
            table = UnwrapIdentifier(trimmed, nameof(tableName));
        }
        else
        {
            var rawSchema = trimmed[..dotIndex];
            var rawTable = trimmed[(dotIndex + 1)..];
            schema = UnwrapIdentifier(rawSchema, nameof(tableName));
            table = UnwrapIdentifier(rawTable, nameof(tableName));
        }

        return (schema, table, $"[{schema}].[{table}]");
    }

    private static string UnwrapIdentifier(string rawSegment, string paramName)
    {
        var startsWithBracket = rawSegment.StartsWith('[');
        var endsWithBracket = rawSegment.EndsWith(']');
        if (startsWithBracket != endsWithBracket)
        {
            throw new ArgumentException(
                $"Invalid SQL Server table identifier '{rawSegment}': mismatched brackets.",
                paramName);
        }

        var unwrapped = startsWithBracket ? rawSegment[1..^1] : rawSegment;
        if (unwrapped.Length == 0 || unwrapped.Length > MaxIdentifierLength)
        {
            throw new ArgumentException(
                $"SQL Server identifier '{unwrapped}' must be between 1 and {MaxIdentifierLength} characters.",
                paramName);
        }

        return unwrapped;
    }

    [GeneratedRegex(@"^(\[?[A-Za-z_][A-Za-z0-9_]*\]?\.)?\[?[A-Za-z_][A-Za-z0-9_]*\]?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableNamePattern();
}

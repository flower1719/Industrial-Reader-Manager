using System.Text;

namespace ReaderCollector.Infrastructure.FileSystem;

public static class FileNameSanitizer
{
    private const int MaxFileNameLength = 128;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string Sanitize(string deviceId)
    {
        if (!TrySanitize(deviceId, out var sanitized))
        {
            throw new ArgumentException("Device identifier cannot be empty or dot-only when sanitized to a file name.", nameof(deviceId));
        }

        return sanitized;
    }

    public static bool TrySanitize(string? input, out string sanitized)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (IsDotOnly(trimmed))
        {
            return false;
        }

        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (IsAllowedChar(ch))
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        var candidate = sb.ToString();
        if (IsDotOnly(candidate))
        {
            return false;
        }

        // Prevent consecutive dots so sanitized file names never contain ".."
        while (candidate.Contains("..", StringComparison.Ordinal))
        {
            candidate = candidate.Replace("..", "__", StringComparison.Ordinal);
        }

        candidate = candidate.Trim('.');
        if (string.IsNullOrEmpty(candidate) || IsDotOnly(candidate))
        {
            return false;
        }

        if (candidate.Length > MaxFileNameLength)
        {
            candidate = candidate[..MaxFileNameLength].TrimEnd('.');
            if (string.IsNullOrEmpty(candidate))
            {
                return false;
            }
        }

        var firstDot = candidate.IndexOf('.');
        var stem = firstDot > 0 ? candidate[..firstDot] : candidate;
        if (WindowsReservedNames.Contains(stem))
        {
            candidate = "_" + candidate;
        }

        sanitized = candidate;
        return true;
    }

    public static string ResolveLogBaseName(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) ||
            string.Equals(deviceId.Trim(), "SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            return "system";
        }

        return TrySanitize(deviceId, out var sanitized) ? sanitized : "unknown";
    }

    private static bool IsAllowedChar(char ch) =>
        (ch >= 'A' && ch <= 'Z') ||
        (ch >= 'a' && ch <= 'z') ||
        (ch >= '0' && ch <= '9') ||
        ch == '_' ||
        ch == '.' ||
        ch == '-';

    private static bool IsDotOnly(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '.')
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.FileSystem;

public sealed partial class DeviceLogFileStore : IDeviceLogFileStore
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly IOptions<CollectorOptions> _options;

    public DeviceLogFileStore(IOptions<CollectorOptions> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public Task<IReadOnlyList<LogFileEntry>> ListFilesAsync(string? deviceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var logsRoot = _options.Value.GetLogsDirectoryPath();
        if (!Directory.Exists(logsRoot))
        {
            return Task.FromResult<IReadOnlyList<LogFileEntry>>(Array.Empty<LogFileEntry>());
        }

        string? filterBaseName = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var trimmed = deviceId.Trim();
            if (string.Equals(trimmed, "SYSTEM", StringComparison.OrdinalIgnoreCase))
            {
                filterBaseName = "system";
            }
            else if (FileNameSanitizer.TrySanitize(trimmed, out var sanitized))
            {
                filterBaseName = sanitized;
            }
            else
            {
                return Task.FromResult<IReadOnlyList<LogFileEntry>>(Array.Empty<LogFileEntry>());
            }
        }

        var entries = new List<LogFileEntry>();
        foreach (var dirPath in Directory.EnumerateDirectories(logsRoot))
        {
            ct.ThrowIfCancellationRequested();

            var dateName = Path.GetFileName(dirPath);
            if (!IsValidDateFolder(dateName))
            {
                continue;
            }

            foreach (var filePath in Directory.EnumerateFiles(dirPath, "*.log"))
            {
                ct.ThrowIfCancellationRequested();

                var info = new FileInfo(filePath);
                if (!info.Exists)
                {
                    continue;
                }

                var baseName = ExtractBaseName(info.Name);
                if (filterBaseName is not null &&
                    !string.Equals(baseName, filterBaseName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var logicalDeviceId = string.Equals(baseName, "system", StringComparison.OrdinalIgnoreCase)
                    ? "SYSTEM"
                    : baseName;

                entries.Add(new LogFileEntry(
                    dateName,
                    info.Name,
                    logicalDeviceId,
                    info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }
        }

        entries.Sort(static (a, b) =>
        {
            var dateCmp = string.Compare(b.Date, a.Date, StringComparison.Ordinal);
            return dateCmp != 0
                ? dateCmp
                : string.Compare(b.FileName, a.FileName, StringComparison.OrdinalIgnoreCase);
        });

        return Task.FromResult<IReadOnlyList<LogFileEntry>>(entries);
    }

    public string ResolveSafeFilePath(string date, string fileName)
    {
        if (string.IsNullOrWhiteSpace(date) || !IsValidDateFolder(date))
        {
            throw new InvalidLogPathException("Invalid log date format. Expected yyyy-MM-dd.");
        }

        if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidLogPathException("Invalid log file name.");
        }

        if (fileName.Contains('/', StringComparison.Ordinal) ||
            fileName.Contains('\\', StringComparison.Ordinal) ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(':', StringComparison.Ordinal) ||
            fileName.Contains('\0', StringComparison.Ordinal) ||
            fileName.IndexOfAny(InvalidFileNameChars) >= 0)
        {
            throw new InvalidLogPathException("Log file name contains forbidden characters or path segments.");
        }

        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidLogPathException("Log file name must not contain directory components.");
        }

        if (!fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || fileName.Length <= 4)
        {
            throw new InvalidLogPathException("Log file name must end with .log.");
        }

        var logsRootFull = Path.GetFullPath(_options.Value.GetLogsDirectoryPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var logsRootPrefix = logsRootFull + Path.DirectorySeparatorChar;
        var expectedDateDir = Path.GetFullPath(Path.Combine(logsRootFull, date));
        var candidateFull = Path.GetFullPath(Path.Combine(expectedDateDir, fileName));

        if (!candidateFull.StartsWith(logsRootPrefix, PathComparison))
        {
            throw new InvalidLogPathException("Resolved log path escapes the configured logs directory.");
        }

        var candidateDir = Path.GetDirectoryName(candidateFull);
        if (!string.Equals(candidateDir, expectedDateDir, PathComparison))
        {
            throw new InvalidLogPathException("Resolved log path does not match the requested date directory.");
        }

        return candidateFull;
    }

    private static bool IsValidDateFolder(string date) =>
        DatePattern().IsMatch(date) &&
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static string ExtractBaseName(string fileName)
    {
        var stem = fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4]
            : fileName;

        var lastDot = stem.LastIndexOf('.');
        if (lastDot > 0 && lastDot < stem.Length - 1)
        {
            var suffix = stem.AsSpan(lastDot + 1);
            var allDigits = true;
            for (var i = 0; i < suffix.Length; i++)
            {
                if (!char.IsAsciiDigit(suffix[i]))
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits)
            {
                return stem[..lastDot];
            }
        }

        return stem;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();
}

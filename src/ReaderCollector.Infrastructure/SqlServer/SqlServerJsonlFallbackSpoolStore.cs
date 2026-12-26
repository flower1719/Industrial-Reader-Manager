using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Infrastructure.Serialization;

namespace ReaderCollector.Infrastructure.SqlServer;

public sealed class SqlServerJsonlFallbackSpoolStore : ISqlServerFallbackSpoolStore, IDisposable
{
    private const long MaxPendingFileBytes = 2L * 1024 * 1024;
    private const long MinFallbackDiskCapMb = 4L;
    private const long BytesPerMb = 1024L * 1024L;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly IOptions<CollectorOptions> _collectorOptions;
    private readonly IOptions<SqlServerSinkOptions> _sqlServerOptions;
    private readonly ILogger<SqlServerJsonlFallbackSpoolStore> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private string? _activeFilePath;

    public SqlServerJsonlFallbackSpoolStore(
        IOptions<CollectorOptions> collectorOptions,
        IOptions<SqlServerSinkOptions> sqlServerOptions,
        ILogger<SqlServerJsonlFallbackSpoolStore> logger)
    {
        _collectorOptions = collectorOptions ?? throw new ArgumentNullException(nameof(collectorOptions));
        _sqlServerOptions = sqlServerOptions ?? throw new ArgumentNullException(nameof(sqlServerOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task AppendBatchAsync(IReadOnlyList<PanelTraceRecord> records, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        var payloadBuffer = SerializeRecordsToJsonlBytes(records);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fallbackDir = ResolveFallbackDirectory();
            Directory.CreateDirectory(fallbackDir);

            var targetPath = ResolveOrRotateActiveFilePath(fallbackDir, payloadBuffer.Length);
            EnforceFallbackDiskCap(fallbackDir, targetPath, payloadBuffer.Length);

            using (var stream = new FileStream(
                targetPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 16384,
                useAsync: false))
            {
                stream.Write(payloadBuffer, 0, payloadBuffer.Length);
                stream.Flush(flushToDisk: true);
            }

            InfrastructureLogMessages.SqlServerFallbackBatchAppended(_logger, records.Count, Path.GetFileName(targetPath));
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<IReadOnlyList<FallbackPendingFile>> ListPendingFilesAsync(CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Seal the current active file so concurrent appends create a new file
            // and never race with compensation replay or deletion.
            _activeFilePath = null;

            var fallbackDir = ResolveFallbackDirectory();
            if (!Directory.Exists(fallbackDir))
            {
                return Array.Empty<FallbackPendingFile>();
            }

            var files = new List<FallbackPendingFile>();
            foreach (var filePath in Directory.EnumerateFiles(fallbackDir, "pending_*.jsonl"))
            {
                ct.ThrowIfCancellationRequested();

                var info = new FileInfo(filePath);
                if (!info.Exists)
                {
                    continue;
                }

                files.Add(new FallbackPendingFile(
                    info.FullName,
                    info.Name,
                    info.Length,
                    new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero)));
            }

            files.Sort(static (a, b) =>
            {
                var nameCmp = string.Compare(a.FileName, b.FileName, StringComparison.Ordinal);
                return nameCmp != 0 ? nameCmp : a.CreatedAt.CompareTo(b.CreatedAt);
            });

            return files;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<IReadOnlyList<PanelTraceRecord>> ReadFileAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeFilePath is not null && string.Equals(_activeFilePath, filePath, PathComparison))
            {
                _activeFilePath = null;
            }

            if (!File.Exists(filePath))
            {
                return Array.Empty<PanelTraceRecord>();
            }

            var records = new List<PanelTraceRecord>();
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 16384,
                useAsync: false);
            using var reader = new StreamReader(stream, Utf8NoBom);

            var lineNumber = 0;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var record = JsonSerializer.Deserialize(line, InfrastructureJsonContext.Default.PanelTraceRecord);
                    if (record is not null)
                    {
                        records.Add(record);
                    }
                }
                catch (JsonException ex)
                {
                    InfrastructureLogMessages.SqlServerFallbackMalformedLineSkipped(_logger, lineNumber, filePath, ex);
                }
            }

            return records;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RewriteRemainingAsync(
        string filePath,
        IReadOnlyList<PanelTraceRecord> remaining,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(remaining);

        var payloadBuffer = remaining.Count > 0 ? SerializeRecordsToJsonlBytes(remaining) : Array.Empty<byte>();

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeFilePath is not null && string.Equals(_activeFilePath, filePath, PathComparison))
            {
                _activeFilePath = null;
            }

            if (remaining.Count == 0)
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                return;
            }

            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 16384,
                    useAsync: false))
                {
                    stream.Write(payloadBuffer, 0, payloadBuffer.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                TryDeleteQuietly(tempPath);
                throw;
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task DeleteFileAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeFilePath is not null && string.Equals(_activeFilePath, filePath, PathComparison))
            {
                _activeFilePath = null;
            }

            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<long> GetPendingRecordCountAsync(CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fallbackDir = ResolveFallbackDirectory();
            if (!Directory.Exists(fallbackDir))
            {
                return 0;
            }

            var totalCount = 0L;
            foreach (var filePath in Directory.EnumerateFiles(fallbackDir, "pending_*.jsonl"))
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(filePath))
                {
                    continue;
                }

                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 16384,
                    useAsync: false);
                using var reader = new StreamReader(stream, Utf8NoBom);

                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        totalCount++;
                    }
                }
            }

            return totalCount;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public void Dispose()
    {
        _syncLock.Dispose();
    }

    private string ResolveFallbackDirectory() =>
        _sqlServerOptions.Value.ResolveFallbackDirectory(_collectorOptions.Value);

    private void EnforceFallbackDiskCap(string fallbackDir, string activeTargetPath, int incomingBytes)
    {
        var capMb = Math.Max(MinFallbackDiskCapMb, _collectorOptions.Value.MaxFallbackDiskMb);
        var capBytes = capMb * BytesPerMb;

        var files = new List<(string FullName, string FileName, long Length, DateTime CreationTimeUtc)>();
        long totalBytes = 0;

        foreach (var filePath in Directory.EnumerateFiles(fallbackDir, "pending_*.jsonl"))
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                continue;
            }

            files.Add((info.FullName, info.Name, info.Length, info.CreationTimeUtc));
            totalBytes += info.Length;
        }

        if (totalBytes + incomingBytes <= capBytes)
        {
            return;
        }

        files.Sort(static (a, b) =>
        {
            var nameCmp = string.Compare(a.FileName, b.FileName, StringComparison.Ordinal);
            return nameCmp != 0 ? nameCmp : a.CreationTimeUtc.CompareTo(b.CreationTimeUtc);
        });

        for (var i = 0; i < files.Count && totalBytes + incomingBytes > capBytes; i++)
        {
            var file = files[i];
            if (string.Equals(file.FullName, activeTargetPath, PathComparison))
            {
                continue;
            }

            try
            {
                if (File.Exists(file.FullName))
                {
                    File.Delete(file.FullName);
                    totalBytes = Math.Max(0L, totalBytes - file.Length);
                    InfrastructureLogMessages.SqlServerFallbackDiskCapEvicted(_logger, capMb, file.FileName, file.Length);
                }
            }
            catch
            {
                // Best-effort eviction; continue scanning next oldest file.
            }
        }
    }

    private string ResolveOrRotateActiveFilePath(string fallbackDir, int incomingBytes)
    {
        if (!string.IsNullOrEmpty(_activeFilePath) && File.Exists(_activeFilePath))
        {
            var length = new FileInfo(_activeFilePath).Length;
            if (length < MaxPendingFileBytes && length + incomingBytes <= MaxPendingFileBytes)
            {
                return _activeFilePath;
            }
        }

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        var shortGuid = Guid.NewGuid().ToString("N")[..8];
        var fileName = $"pending_{timestamp}_{shortGuid}.jsonl";
        _activeFilePath = Path.Combine(fallbackDir, fileName);
        return _activeFilePath;
    }

    private static byte[] SerializeRecordsToJsonlBytes(IReadOnlyList<PanelTraceRecord> records)
    {
        using var memory = new MemoryStream(records.Count * 224);
        for (var i = 0; i < records.Count; i++)
        {
            JsonSerializer.Serialize(memory, records[i], InfrastructureJsonContext.Default.PanelTraceRecord);
            memory.WriteByte((byte)'\n');
        }

        return memory.ToArray();
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}

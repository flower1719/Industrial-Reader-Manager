using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;

namespace ReaderCollector.Infrastructure.FileSystem;

public sealed partial class RollingDeviceLogWriter : IDeviceLogWriter, IHostedService, IDisposable
{
    private const int ChannelCapacity = 20_000;
    private const int DiskCheckWriteInterval = 200;
    private const int MaxOpenWriters = 64;
    private const int MinLogEntryChars = 256;
    private const string TruncatedSuffix = "...[truncated]";
    private static readonly TimeSpan DiskCheckTimeInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LowDiskBroadcastCooldown = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int NewLineByteCount = Encoding.UTF8.GetByteCount(Environment.NewLine);

    private readonly IOptions<CollectorOptions> _options;
    private readonly IDiskSpaceMonitor _diskSpaceMonitor;
    private readonly ILogger<RollingDeviceLogWriter> _logger;
    private readonly IRealtimeLogBroadcaster? _broadcaster;

    private readonly Channel<LogQueueItem> _channel;
    private readonly ConcurrentQueue<TaskCompletionSource> _droppedFlushWaiters = new();
    private readonly Lock _writerLock = new();
    private readonly Dictionary<WriterKey, ActiveWriter> _writers = new();

    private int _writesSinceDiskCheck;
    private long _lastDiskCheckTimestamp;
    private long _lastLowDiskBroadcastTimestamp;
    private long _droppedCount;

    private Task? _consumerTask;
    private int _started;
    private int _disposed;

    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    public RollingDeviceLogWriter(
        IOptions<CollectorOptions> options,
        IDiskSpaceMonitor diskSpaceMonitor,
        ILogger<RollingDeviceLogWriter> logger,
        IRealtimeLogBroadcaster? broadcaster = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _diskSpaceMonitor = diskSpaceMonitor ?? throw new ArgumentNullException(nameof(diskSpaceMonitor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _broadcaster = broadcaster;

        _channel = Channel.CreateBounded<LogQueueItem>(
            new BoundedChannelOptions(ChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            },
            OnItemDropped);

        _lastDiskCheckTimestamp = Stopwatch.GetTimestamp();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
        {
            _consumerTask = Task.Run(ConsumeLoopAsync, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _channel.Writer.TryComplete();

        var consumer = _consumerTask;
        if (consumer is not null)
        {
            try
            {
                await consumer.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FlushAndCloseAllWriters();
            }
        }
        else
        {
            DrainSynchronously();
            FlushAndCloseAllWriters();
        }
    }

    public ValueTask WriteAsync(DeviceLogWriteEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return ValueTask.CompletedTask;
        }

        var boundedEntry = BoundEntryPayload(entry, Math.Max(MinLogEntryChars, _options.Value.MaxLogEntryChars));
        _channel.Writer.TryWrite(LogQueueItem.ForEntry(boundedEntry));
        return ValueTask.CompletedTask;
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var consumer = _consumerTask;
        if (consumer is null)
        {
            DrainSynchronously();
            return;
        }

        if (consumer.IsCompleted)
        {
            FlushAllWriters();
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite(LogQueueItem.ForFlushMarker(tcs)))
        {
            await consumer.WaitAsync(ct).ConfigureAwait(false);
            FlushAllWriters();
            return;
        }

        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void PurgeOldDirectories(int retentionDays)
    {
        if (retentionDays < 1)
        {
            return;
        }

        var logsRoot = _options.Value.GetLogsDirectoryPath();
        if (!Directory.Exists(logsRoot))
        {
            return;
        }

        var cutoffDate = DateOnly.FromDateTime(DateTime.Now).AddDays(-retentionDays);

        lock (_writerLock)
        {
            foreach (var dirPath in Directory.EnumerateDirectories(logsRoot))
            {
                var dirName = Path.GetFileName(dirPath);
                if (!TryParseDateFolder(dirName, out var dirDate))
                {
                    continue;
                }

                if (dirDate < cutoffDate)
                {
                    DeleteDateDirectoryLocked(dirName, dirPath);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        while (_channel.Reader.TryRead(out var item))
        {
            item.FlushCompletion?.TrySetResult();
        }

        FlushAndCloseAllWriters();
        CompleteDroppedFlushWaiters();
    }

    private void OnItemDropped(LogQueueItem dropped)
    {
        // If extreme load drops a flush marker via DropOldest, every entry ahead of it
        // has already been processed or dropped; track its completion so FlushAsync never stalls.
        if (dropped.FlushCompletion is not null)
        {
            _droppedFlushWaiters.Enqueue(dropped.FlushCompletion);
        }
        else if (dropped.Entry is not null)
        {
            Interlocked.Increment(ref _droppedCount);
        }
    }

    private static DeviceLogWriteEntry BoundEntryPayload(DeviceLogWriteEntry entry, int maxChars)
    {
        var truncatedMessage = TruncateIfNeeded(entry.Message, maxChars);
        var truncatedHex = TruncateIfNeeded(entry.RawHex, maxChars);

        if (ReferenceEquals(truncatedMessage, entry.Message) &&
            ReferenceEquals(truncatedHex, entry.RawHex))
        {
            return entry;
        }

        return entry with
        {
            Message = truncatedMessage ?? string.Empty,
            RawHex = truncatedHex
        };
    }

    private static string? TruncateIfNeeded(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
        {
            return value;
        }

        var prefixLength = Math.Max(0, maxChars - TruncatedSuffix.Length);
        return string.Concat(value.AsSpan(0, prefixLength), TruncatedSuffix);
    }

    private async Task ConsumeLoopAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var processedInBurst = 0;
                while (processedInBurst < 64 && _channel.Reader.TryRead(out var item))
                {
                    ProcessItem(item);
                    processedInBurst++;
                }

                if (!_droppedFlushWaiters.IsEmpty || !_channel.Reader.TryPeek(out _))
                {
                    FlushAllWriters();
                    CompleteDroppedFlushWaiters();
                }
            }
        }
        finally
        {
            FlushAndCloseAllWriters();
            CompleteDroppedFlushWaiters();
        }
    }

    private void DrainSynchronously()
    {
        while (_channel.Reader.TryRead(out var item))
        {
            ProcessItem(item);
        }

        FlushAllWriters();
        CompleteDroppedFlushWaiters();
    }

    private void ProcessItem(in LogQueueItem item)
    {
        if (item.Entry is not null)
        {
            try
            {
                WriteEntry(item.Entry);
                MaybeCheckDiskSpace();
            }
            catch (Exception ex)
            {
                InfrastructureLogMessages.DeviceLogWriteFailed(_logger, item.Entry.DeviceId, ex);
            }
        }

        if (item.FlushCompletion is not null)
        {
            FlushAllWriters();
            item.FlushCompletion.TrySetResult();
            CompleteDroppedFlushWaiters();
        }
    }

    private void WriteEntry(DeviceLogWriteEntry entry)
    {
        var occurredAt = entry.OccurredAt == default ? DateTimeOffset.Now : entry.OccurredAt;
        var dateFolder = occurredAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var baseName = FileNameSanitizer.ResolveLogBaseName(entry.DeviceId);
        var line = FormatLine(entry, occurredAt);
        var lineBytes = Encoding.UTF8.GetByteCount(line) + NewLineByteCount;
        var maxFileBytes = Math.Max(1L, _options.Value.LogMaxFileSizeMb) * 1024L * 1024L;

        lock (_writerLock)
        {
            var key = new WriterKey(dateFolder, baseName);
            if (!_writers.TryGetValue(key, out var writerState))
            {
                EvictStaleWritersLocked(dateFolder);
                writerState = OpenOrResumeWriterLocked(dateFolder, baseName, maxFileBytes);
                _writers[key] = writerState;
            }

            if (writerState.CurrentSize >= maxFileBytes ||
                (writerState.CurrentSize > 0 && writerState.CurrentSize + lineBytes > maxFileBytes))
            {
                writerState.Dispose();
                var nextIndex = FindNextAvailableRollIndex(
                    Path.Combine(_options.Value.GetLogsDirectoryPath(), dateFolder),
                    baseName,
                    writerState.RollIndex + 1,
                    maxFileBytes);
                writerState = OpenWriterAtIndexLocked(dateFolder, baseName, nextIndex);
                _writers[key] = writerState;
            }

            writerState.Writer.WriteLine(line);
            writerState.CurrentSize += lineBytes;
            writerState.LastUsedTicks = Stopwatch.GetTimestamp();
        }
    }

    private void MaybeCheckDiskSpace()
    {
        _writesSinceDiskCheck++;
        var nowTicks = Stopwatch.GetTimestamp();
        if (_writesSinceDiskCheck < DiskCheckWriteInterval &&
            Stopwatch.GetElapsedTime(_lastDiskCheckTimestamp, nowTicks) < DiskCheckTimeInterval)
        {
            return;
        }

        _writesSinceDiskCheck = 0;
        _lastDiskCheckTimestamp = nowTicks;

        var status = _diskSpaceMonitor.CheckDiskSpace();
        if (!status.IsLow)
        {
            return;
        }

        var minFreeMb = Math.Max(0, _options.Value.MinFreeDiskMb);
        InfrastructureLogMessages.LowDiskSpaceDetected(_logger, status.RootPath, status.FreeMb, minFreeMb);

        if (_broadcaster is not null &&
            (_lastLowDiskBroadcastTimestamp == 0 ||
             Stopwatch.GetElapsedTime(_lastLowDiskBroadcastTimestamp, nowTicks) >= LowDiskBroadcastCooldown))
        {
            _lastLowDiskBroadcastTimestamp = nowTicks;
            try
            {
                _broadcaster.Publish(new RealtimeLogEvent
                {
                    Kind = RealtimeLogKinds.Event,
                    DeviceId = "SYSTEM",
                    NetworkZone = string.Empty,
                    Level = EventLogLevels.Warn,
                    Category = EventLogCategories.System,
                    Message = $"磁盘剩余空间不足：{status.RootPath} 仅剩 {status.FreeMb:F1} MB（保护阈值 {minFreeMb} MB），正在自动清理最旧历史日志目录。",
                    OccurredAt = DateTimeOffset.Now
                });
            }
            catch
            {
                // Broadcaster failure must never disrupt disk protection.
            }
        }

        ReclaimOldestLogDirectories();
    }

    private void ReclaimOldestLogDirectories()
    {
        var logsRoot = _options.Value.GetLogsDirectoryPath();
        if (!Directory.Exists(logsRoot))
        {
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var candidates = new List<(DateOnly Date, string Name, string FullPath)>();

        foreach (var dirPath in Directory.EnumerateDirectories(logsRoot))
        {
            var dirName = Path.GetFileName(dirPath);
            if (TryParseDateFolder(dirName, out var dirDate) && dirDate < today)
            {
                candidates.Add((dirDate, dirName, dirPath));
            }
        }

        candidates.Sort(static (a, b) => a.Date.CompareTo(b.Date));

        foreach (var candidate in candidates)
        {
            lock (_writerLock)
            {
                DeleteDateDirectoryLocked(candidate.Name, candidate.FullPath);
            }

            var recheck = _diskSpaceMonitor.CheckDiskSpace();
            if (!recheck.IsLow)
            {
                break;
            }
        }
    }

    private void DeleteDateDirectoryLocked(string dateFolder, string fullPath)
    {
        List<WriterKey>? keysToRemove = null;
        foreach (var pair in _writers)
        {
            if (string.Equals(pair.Key.DateFolder, dateFolder, StringComparison.Ordinal))
            {
                keysToRemove ??= new List<WriterKey>();
                keysToRemove.Add(pair.Key);
            }
        }

        if (keysToRemove is not null)
        {
            foreach (var key in keysToRemove)
            {
                if (_writers.Remove(key, out var writer))
                {
                    writer.Dispose();
                }
            }
        }

        try
        {
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
                InfrastructureLogMessages.LogDirectoryPurged(_logger, dateFolder);
            }
        }
        catch (Exception ex)
        {
            InfrastructureLogMessages.LogDirectoryPurgeFailed(_logger, fullPath, ex);
        }
    }

    private ActiveWriter OpenOrResumeWriterLocked(string dateFolder, string baseName, long maxFileBytes)
    {
        var dateDir = Path.Combine(_options.Value.GetLogsDirectoryPath(), dateFolder);
        Directory.CreateDirectory(dateDir);

        var highestIndex = 0;
        var baseFilePath = BuildLogFilePath(dateDir, baseName, 0);
        var hasAnyExisting = File.Exists(baseFilePath);

        foreach (var filePath in Directory.EnumerateFiles(dateDir, $"{baseName}.*.log"))
        {
            var fileName = Path.GetFileName(filePath);
            if (TryParseRollIndex(fileName, baseName, out var index))
            {
                hasAnyExisting = true;
                if (index > highestIndex)
                {
                    highestIndex = index;
                }
            }
        }

        var targetIndex = 0;
        if (hasAnyExisting)
        {
            var candidatePath = BuildLogFilePath(dateDir, baseName, highestIndex);
            var existingLength = File.Exists(candidatePath) ? new FileInfo(candidatePath).Length : 0L;
            targetIndex = existingLength >= maxFileBytes ? highestIndex + 1 : highestIndex;
        }

        return OpenWriterAtIndexLocked(dateFolder, baseName, targetIndex);
    }

    private ActiveWriter OpenWriterAtIndexLocked(string dateFolder, string baseName, int rollIndex)
    {
        var dateDir = Path.Combine(_options.Value.GetLogsDirectoryPath(), dateFolder);
        Directory.CreateDirectory(dateDir);

        var filePath = BuildLogFilePath(dateDir, baseName, rollIndex);
        var stream = new FileStream(
            filePath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16384,
            useAsync: false);
        var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 16384, leaveOpen: false);

        return new ActiveWriter(filePath, rollIndex, stream, writer, stream.Length, Stopwatch.GetTimestamp());
    }

    private void EvictStaleWritersLocked(string currentDateFolder)
    {
        if (_writers.Count == 0)
        {
            return;
        }

        List<WriterKey>? toRemove = null;
        foreach (var pair in _writers)
        {
            if (!string.Equals(pair.Key.DateFolder, currentDateFolder, StringComparison.Ordinal))
            {
                toRemove ??= new List<WriterKey>();
                toRemove.Add(pair.Key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var key in toRemove)
            {
                if (_writers.Remove(key, out var writer))
                {
                    writer.Dispose();
                }
            }
        }

        while (_writers.Count >= MaxOpenWriters)
        {
            WriterKey? oldestKey = null;
            var oldestTicks = long.MaxValue;
            foreach (var pair in _writers)
            {
                if (pair.Value.LastUsedTicks < oldestTicks)
                {
                    oldestTicks = pair.Value.LastUsedTicks;
                    oldestKey = pair.Key;
                }
            }

            if (oldestKey is null)
            {
                break;
            }

            if (_writers.Remove(oldestKey.Value, out var evicted))
            {
                evicted.Dispose();
            }
        }
    }

    private void FlushAllWriters()
    {
        lock (_writerLock)
        {
            foreach (var writerState in _writers.Values)
            {
                try
                {
                    writerState.Writer.Flush();
                    writerState.Stream.Flush();
                }
                catch
                {
                    // Individual stream flush errors should not block remaining streams.
                }
            }
        }
    }

    private void FlushAndCloseAllWriters()
    {
        lock (_writerLock)
        {
            foreach (var writerState in _writers.Values)
            {
                writerState.Dispose();
            }

            _writers.Clear();
        }
    }

    private void CompleteDroppedFlushWaiters()
    {
        while (_droppedFlushWaiters.TryDequeue(out var tcs))
        {
            tcs.TrySetResult();
        }
    }

    private static int FindNextAvailableRollIndex(string dateDir, string baseName, int startIndex, long maxFileBytes)
    {
        var index = startIndex;
        while (true)
        {
            var path = BuildLogFilePath(dateDir, baseName, index);
            if (!File.Exists(path) || new FileInfo(path).Length < maxFileBytes)
            {
                return index;
            }

            index++;
        }
    }

    private static string BuildLogFilePath(string dateDir, string baseName, int rollIndex) =>
        rollIndex == 0
            ? Path.Combine(dateDir, $"{baseName}.log")
            : Path.Combine(dateDir, $"{baseName}.{rollIndex}.log");

    private static bool TryParseRollIndex(string fileName, string baseName, out int index)
    {
        index = 0;
        var prefix = baseName + ".";
        const string suffix = ".log";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var middleLength = fileName.Length - prefix.Length - suffix.Length;
        if (middleLength <= 0)
        {
            return false;
        }

        var middle = fileName.AsSpan(prefix.Length, middleLength);
        return int.TryParse(middle, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index > 0;
    }

    private static string FormatLine(DeviceLogWriteEntry entry, DateTimeOffset occurredAt)
    {
        var timestamp = occurredAt.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        var level = string.IsNullOrWhiteSpace(entry.Level) ? EventLogLevels.Info : entry.Level.Trim().ToUpperInvariant();
        var category = string.IsNullOrWhiteSpace(entry.Category) ? EventLogCategories.System : entry.Category.Trim().ToUpperInvariant();
        var message = SanitizeSingleLine(entry.Message);

        if (string.IsNullOrWhiteSpace(entry.RawHex))
        {
            return $"[{timestamp}] [{level}] [{category}] {message}";
        }

        return $"[{timestamp}] [{level}] [{category}] {message} [HEX: {SanitizeSingleLine(entry.RawHex)}]";
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }

    private static bool TryParseDateFolder(string name, out DateOnly date)
    {
        if (DateFolderRegex().IsMatch(name) &&
            DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return true;
        }

        date = default;
        return false;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DateFolderRegex();

    private readonly record struct WriterKey(string DateFolder, string BaseName);

    private readonly struct LogQueueItem
    {
        private LogQueueItem(DeviceLogWriteEntry? entry, TaskCompletionSource? flushCompletion)
        {
            Entry = entry;
            FlushCompletion = flushCompletion;
        }

        public DeviceLogWriteEntry? Entry { get; }
        public TaskCompletionSource? FlushCompletion { get; }

        public static LogQueueItem ForEntry(DeviceLogWriteEntry entry) => new(entry, null);
        public static LogQueueItem ForFlushMarker(TaskCompletionSource completion) => new(null, completion);
    }

    private sealed class ActiveWriter : IDisposable
    {
        public ActiveWriter(
            string filePath,
            int rollIndex,
            FileStream stream,
            StreamWriter writer,
            long currentSize,
            long lastUsedTicks)
        {
            FilePath = filePath;
            RollIndex = rollIndex;
            Stream = stream;
            Writer = writer;
            CurrentSize = currentSize;
            LastUsedTicks = lastUsedTicks;
        }

        public string FilePath { get; }
        public int RollIndex { get; }
        public FileStream Stream { get; }
        public StreamWriter Writer { get; }
        public long CurrentSize { get; set; }
        public long LastUsedTicks { get; set; }

        public void Dispose()
        {
            try
            {
                Writer.Flush();
            }
            catch
            {
                // Ignore errors while closing writer.
            }

            try
            {
                Writer.Dispose();
            }
            catch
            {
                // Ignore errors while closing writer.
            }
        }
    }
}

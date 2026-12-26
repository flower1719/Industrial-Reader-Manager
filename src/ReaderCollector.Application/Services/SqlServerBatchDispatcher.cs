using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class SqlServerBatchDispatcher : ISqlServerBatchDispatcher, IHostedService
{
    private static readonly TimeSpan OverflowLogCooldown = TimeSpan.FromSeconds(10);

    private readonly IExternalTraceSink _sink;
    private readonly ISqlServerFallbackSpoolStore _spoolStore;
    private readonly IDeviceLogWriter _deviceLogWriter;
    private readonly IRealtimeLogBroadcaster _broadcaster;
    private readonly IOptions<SqlServerSinkOptions> _options;
    private readonly ILogger<SqlServerBatchDispatcher> _logger;
    private readonly IRuntimeDatabaseConfigService? _runtimeConfigService;

    private readonly int _capacity;
    private readonly Channel<PanelTraceRecord> _channel;

    private Task? _consumerTask;
    private int _started;
    private long _lastOverflowAlertTicks;
    private long _overflowSpilledSinceAlert;

    public SqlServerBatchDispatcher(
        IExternalTraceSink sink,
        ISqlServerFallbackSpoolStore spoolStore,
        IDeviceLogWriter deviceLogWriter,
        IRealtimeLogBroadcaster broadcaster,
        IOptions<SqlServerSinkOptions> options,
        ILogger<SqlServerBatchDispatcher> logger,
        IRuntimeDatabaseConfigService? runtimeConfigService = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _spoolStore = spoolStore ?? throw new ArgumentNullException(nameof(spoolStore));
        _deviceLogWriter = deviceLogWriter ?? throw new ArgumentNullException(nameof(deviceLogWriter));
        _broadcaster = broadcaster ?? throw new ArgumentNullException(nameof(broadcaster));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _runtimeConfigService = runtimeConfigService;

        var opt = _options.Value;
        _capacity = opt.ChannelCapacity > 0 ? opt.ChannelCapacity : 20_000;

        _channel = Channel.CreateBounded<PanelTraceRecord>(
            new BoundedChannelOptions(_capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
    }

    public bool IsEnabled =>
        _sink.IsEnabled && (_runtimeConfigService is null || _runtimeConfigService.Current.SqlServerEnabled);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureConsumerStarted();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        CompleteAndDrainAsync(TimeSpan.FromSeconds(10));

    public ValueTask EnqueueAsync(PanelTraceRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!IsEnabled)
        {
            return ValueTask.CompletedTask;
        }

        EnsureConsumerStarted();

        // OOM & backpressure protection: non-blocking TryWrite.
        // If channel is full, immediately overflow directly to SQL Server fallback spool
        // without blocking BarcodeIngestionPipeline or growing memory unboundedly.
        if (_channel.Writer.TryWrite(record))
        {
            return ValueTask.CompletedTask;
        }

        return HandleNonBlockingWriteFailureAsync(record);
    }

    public async Task CompleteAndDrainAsync(TimeSpan timeout)
    {
        _channel.Writer.TryComplete();

        var consumer = Volatile.Read(ref _consumerTask);
        if (consumer is null || consumer.IsCompleted)
        {
            return;
        }

        var effectiveTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : timeout;
        try
        {
            await consumer.WaitAsync(effectiveTimeout).ConfigureAwait(false);
            ApplicationLogMessages.SqlServerDispatcherDrained(_logger);
        }
        catch (TimeoutException)
        {
            ApplicationLogMessages.SqlServerDispatcherDrainTimeout(_logger, effectiveTimeout.TotalMilliseconds);
        }
    }

    private void EnsureConsumerStarted()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
        {
            var batchSize = GetEffectiveBatchSize();
            var flushMs = GetEffectiveFlushIntervalMs();
            Volatile.Write(ref _consumerTask, Task.Run(RunConsumerAsync, CancellationToken.None));
            ApplicationLogMessages.SqlServerDispatcherStarted(_logger, _capacity, batchSize, flushMs);
        }
    }

    private async ValueTask HandleNonBlockingWriteFailureAsync(PanelTraceRecord record)
    {
        if (_channel.Reader.Completion.IsCompleted)
        {
            ApplicationLogMessages.SqlServerDispatcherEnqueueAfterClose(_logger, record.SubEqpId);
            return;
        }

        try
        {
            await _spoolStore.AppendBatchAsync([record], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception spoolEx)
        {
            ApplicationLogMessages.SqlServerFallbackSpoolFailed(_logger, 1, spoolEx);
        }

        var spilled = Interlocked.Increment(ref _overflowSpilledSinceAlert);
        var nowTicks = Stopwatch.GetTimestamp();
        var lastTicks = Volatile.Read(ref _lastOverflowAlertTicks);
        if (lastTicks == 0 || Stopwatch.GetElapsedTime(lastTicks, nowTicks) >= OverflowLogCooldown)
        {
            if (Interlocked.CompareExchange(ref _lastOverflowAlertTicks, nowTicks, lastTicks) == lastTicks)
            {
                var countSinceLast = Interlocked.Exchange(ref _overflowSpilledSinceAlert, 0);
                var reportedCount = countSinceLast > 0 ? countSinceLast : spilled;

                ApplicationLogMessages.SqlServerDispatcherOverflowSpilled(_logger, reportedCount);

                var alertTime = DateTimeOffset.UtcNow;
                var alertMsg = $"SQL Server 批量分发队列已满（容量 {_capacity}），已将 {reportedCount} 条过站记录直接溢出落盘至本地兜底目录，等待自动补传。";

                try
                {
                    await _deviceLogWriter.WriteAsync(
                        new DeviceLogWriteEntry(
                            "SYSTEM",
                            EventLogLevels.Warn,
                            EventLogCategories.SqlServer,
                            alertMsg,
                            alertTime),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Local file logging error must never propagate to ingestion pipeline.
                }

                _broadcaster.Publish(new RealtimeLogEvent
                {
                    Kind = RealtimeLogKinds.Event,
                    DeviceId = "SYSTEM",
                    NetworkZone = string.Empty,
                    Level = EventLogLevels.Warn,
                    Category = EventLogCategories.SqlServer,
                    Message = alertMsg,
                    OccurredAt = alertTime
                });
            }
        }
    }

    private async Task RunConsumerAsync()
    {
        var reader = _channel.Reader;
        var rawBatch = new List<PanelTraceRecord>(GetEffectiveBatchSize());
        var dedupedBatch = new List<PanelTraceRecord>(GetEffectiveBatchSize());
        var seenInBatch = new Dictionary<BatchDedupKey, DateTimeOffset>(GetEffectiveBatchSize());
        var ticksPerMs = Stopwatch.Frequency / 1000.0;

        try
        {
            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var batchSize = GetEffectiveBatchSize();
                var flushIntervalMs = GetEffectiveFlushIntervalMs();

                rawBatch.Clear();

                if (!reader.TryRead(out var first))
                {
                    continue;
                }

                rawBatch.Add(first);

                if (rawBatch.Count < batchSize)
                {
                    var deadlineTicks = Stopwatch.GetTimestamp() + (long)(flushIntervalMs * ticksPerMs);

                    while (rawBatch.Count < batchSize)
                    {
                        while (rawBatch.Count < batchSize && reader.TryRead(out var next))
                        {
                            rawBatch.Add(next);
                        }

                        if (rawBatch.Count >= batchSize || reader.Completion.IsCompleted)
                        {
                            break;
                        }

                        var remainingMs = (deadlineTicks - Stopwatch.GetTimestamp()) / ticksPerMs;
                        if (remainingMs <= 1.0)
                        {
                            break;
                        }

                        using var windowCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(remainingMs));
                        try
                        {
                            var hasMore = await reader.WaitToReadAsync(windowCts.Token).ConfigureAwait(false);
                            if (!hasMore)
                            {
                                break;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }

                await FlushBatchAsync(rawBatch, dedupedBatch, seenInBatch).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.SqlServerDispatcherFatalError(_logger, ex);
        }
    }

    private async Task FlushBatchAsync(
        List<PanelTraceRecord> rawBatch,
        List<PanelTraceRecord> dedupedBatch,
        Dictionary<BatchDedupKey, DateTimeOffset> seenInBatch)
    {
        dedupedBatch.Clear();
        seenInBatch.Clear();

        var runtime = _runtimeConfigService?.Current;
        var opt = _options.Value;

        var configuredDedupWindow = runtime?.SqlServerDedupWindowSeconds ?? opt.DedupWindowSeconds;
        var enableDbDedupCheck = runtime?.SqlServerEnableDatabaseDedupCheck ?? opt.EnableDatabaseDedupCheck;
        var sinkOverrideWindow = configuredDedupWindow > 0 ? configuredDedupWindow : 0;
        var intraBatchDropped = 0;
        var maxEffectiveWindowSec = 0;

        for (var i = 0; i < rawBatch.Count; i++)
        {
            var record = rawBatch[i];
            var recordWindowSec = sinkOverrideWindow > 0
                ? sinkOverrideWindow
                : Math.Max(0, record.EffectiveDedupWindowSeconds);

            if (recordWindowSec > 0 && !string.IsNullOrEmpty(record.PanelId))
            {
                var key = new BatchDedupKey(record.SubEqpId, record.PanelId);
                if (seenInBatch.TryGetValue(key, out var existingTime) &&
                    record.DateTime >= existingTime &&
                    (record.DateTime - existingTime).TotalSeconds < recordWindowSec)
                {
                    intraBatchDropped++;
                    continue;
                }

                seenInBatch[key] = record.DateTime;
            }

            if (record.EffectiveDedupWindowSeconds > maxEffectiveWindowSec)
            {
                maxEffectiveWindowSec = record.EffectiveDedupWindowSeconds;
            }

            dedupedBatch.Add(record);
        }

        if (dedupedBatch.Count == 0)
        {
            return;
        }

        var dbDedupWindowSeconds = !enableDbDedupCheck
            ? 0
            : (sinkOverrideWindow > 0 ? sinkOverrideWindow : maxEffectiveWindowSec);

        try
        {
            var result = await _sink
                .InsertBatchAsync(dedupedBatch, dbDedupWindowSeconds, isReplay: false, CancellationToken.None)
                .ConfigureAwait(false);
            result.EnsureAllAttempted(dedupedBatch.Count);

            ApplicationLogMessages.SqlServerBatchDispatched(
                _logger,
                result.AttemptedCount,
                result.InsertedCount,
                result.DeduplicatedCount,
                intraBatchDropped);
        }
        catch (Exception dbEx)
        {
            ApplicationLogMessages.SqlServerBatchInsertFailed(_logger, dedupedBatch.Count, dbEx);

            var fallbackSucceeded = false;
            try
            {
                await _spoolStore.AppendBatchAsync(dedupedBatch, CancellationToken.None).ConfigureAwait(false);
                fallbackSucceeded = true;
            }
            catch (Exception spoolEx)
            {
                ApplicationLogMessages.SqlServerFallbackSpoolFailed(_logger, dedupedBatch.Count, spoolEx);
            }

            var alertTime = DateTimeOffset.UtcNow;
            var alertMessage = fallbackSucceeded
                ? $"SQL Server 批量写入失败（{dedupedBatch.Count} 条），已降级写入本地 SQL Server 兜底目录等待自动补传：{dbEx.Message}"
                : $"SQL Server 批量写入及本地兜底写入均失败（{dedupedBatch.Count} 条）：{dbEx.Message}";

            try
            {
                await _deviceLogWriter.WriteAsync(
                    new DeviceLogWriteEntry(
                        "SYSTEM",
                        EventLogLevels.Error,
                        EventLogCategories.SqlServer,
                        alertMessage,
                        alertTime),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Local file logging errors must never break dispatcher loop.
            }

            _broadcaster.Publish(new RealtimeLogEvent
            {
                Kind = RealtimeLogKinds.Event,
                DeviceId = "SYSTEM",
                NetworkZone = string.Empty,
                Level = EventLogLevels.Error,
                Category = EventLogCategories.SqlServer,
                Message = alertMessage,
                OccurredAt = alertTime
            });
        }
    }

    private int GetEffectiveBatchSize()
    {
        var configured = _runtimeConfigService?.Current.SqlServerBatchSize ?? _options.Value.BatchSize;
        return configured > 0 ? configured : 100;
    }

    private int GetEffectiveFlushIntervalMs()
    {
        var configured = _runtimeConfigService?.Current.SqlServerBatchFlushIntervalMs ?? _options.Value.BatchFlushIntervalMs;
        return configured > 0 ? configured : 500;
    }

    private readonly struct BatchDedupKey : IEquatable<BatchDedupKey>
    {
        public BatchDedupKey(string subEqpId, string panelId)
        {
            SubEqpId = subEqpId ?? string.Empty;
            PanelId = panelId ?? string.Empty;
        }

        public string SubEqpId { get; }
        public string PanelId { get; }

        public bool Equals(BatchDedupKey other) =>
            StringComparer.OrdinalIgnoreCase.Equals(SubEqpId, other.SubEqpId) &&
            StringComparer.Ordinal.Equals(PanelId, other.PanelId);

        public override bool Equals(object? obj) => obj is BatchDedupKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(SubEqpId),
                StringComparer.Ordinal.GetHashCode(PanelId));
    }
}

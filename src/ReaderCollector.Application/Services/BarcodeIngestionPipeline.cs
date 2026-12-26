using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Services;

public sealed class BarcodeIngestionPipeline : IBarcodeIngestionPipeline, IHostedService
{
    private readonly DeviceRuntimeRegistry _runtimeRegistry;
    private readonly IBarcodeRepository _barcodeRepository;
    private readonly IFallbackSpoolStore _fallbackSpoolStore;
    private readonly IDeviceLogWriter _deviceLogWriter;
    private readonly IRealtimeLogBroadcaster _broadcaster;
    private readonly ILogger<BarcodeIngestionPipeline> _logger;
    private readonly ISqlServerBatchDispatcher? _sqlServerDispatcher;
    private readonly IOptions<SqlServerSinkOptions> _sqlServerOptions;
    private readonly IRuntimeDatabaseConfigService? _runtimeConfigService;

    private readonly int _capacity;
    private readonly int _batchSize;
    private readonly int _flushIntervalMs;
    private readonly Channel<PipelineEnvelope> _channel;

    private Task? _consumerTask;
    private int _started;

    public BarcodeIngestionPipeline(
        DeviceRuntimeRegistry runtimeRegistry,
        IBarcodeRepository barcodeRepository,
        IFallbackSpoolStore fallbackSpoolStore,
        IDeviceLogWriter deviceLogWriter,
        IRealtimeLogBroadcaster broadcaster,
        IOptions<CollectorOptions> options,
        ILogger<BarcodeIngestionPipeline> logger,
        ISqlServerBatchDispatcher? sqlServerDispatcher = null,
        IOptions<SqlServerSinkOptions>? sqlServerOptions = null,
        IRuntimeDatabaseConfigService? runtimeConfigService = null)
    {
        _runtimeRegistry = runtimeRegistry ?? throw new ArgumentNullException(nameof(runtimeRegistry));
        _barcodeRepository = barcodeRepository ?? throw new ArgumentNullException(nameof(barcodeRepository));
        _fallbackSpoolStore = fallbackSpoolStore ?? throw new ArgumentNullException(nameof(fallbackSpoolStore));
        _deviceLogWriter = deviceLogWriter ?? throw new ArgumentNullException(nameof(deviceLogWriter));
        _broadcaster = broadcaster ?? throw new ArgumentNullException(nameof(broadcaster));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sqlServerDispatcher = sqlServerDispatcher;
        _sqlServerOptions = sqlServerOptions ?? Microsoft.Extensions.Options.Options.Create(new SqlServerSinkOptions());
        _runtimeConfigService = runtimeConfigService;

        var opt = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _capacity = opt.PipelineCapacity > 0 ? opt.PipelineCapacity : 10_000;
        _batchSize = opt.BatchSize > 0 ? opt.BatchSize : 50;
        _flushIntervalMs = opt.BatchFlushIntervalMs > 0 ? opt.BatchFlushIntervalMs : 100;

        _channel = Channel.CreateBounded<PipelineEnvelope>(
            new BoundedChannelOptions(_capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
        {
            _consumerTask = Task.Run(RunConsumerAsync, CancellationToken.None);
            ApplicationLogMessages.PipelineStarted(_logger, _capacity, _batchSize, _flushIntervalMs);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        CompleteAndDrainAsync(TimeSpan.FromSeconds(10));

    public ValueTask EnqueueAsync(ReaderMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Continuous readers can send idle frames many times per second.
        // Decide at reception, before allocating an ID or taking a queue slot.
        if (message.IsNoRead && _runtimeRegistry.GetDeviceConfig(message.DeviceId)?.IgnoreNoRead == true)
        {
            return ValueTask.CompletedTask;
        }

        var envelope = new PipelineEnvelope(Guid.NewGuid().ToString("D"), message);
        if (_channel.Writer.TryWrite(envelope))
        {
            return ValueTask.CompletedTask;
        }

        return EnqueueSlowAsync(envelope, ct);
    }

    public async Task CompleteAndDrainAsync(TimeSpan timeout)
    {
        _channel.Writer.TryComplete();

        var effectiveTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : timeout;
        var consumer = _consumerTask;
        if (consumer is not null && !consumer.IsCompleted)
        {
            try
            {
                await consumer.WaitAsync(effectiveTimeout).ConfigureAwait(false);
                ApplicationLogMessages.PipelineDrained(_logger);
            }
            catch (TimeoutException)
            {
                ApplicationLogMessages.PipelineDrainTimeout(_logger, effectiveTimeout.TotalMilliseconds);
            }
        }

        if (_sqlServerDispatcher is { IsEnabled: true })
        {
            await _sqlServerDispatcher.CompleteAndDrainAsync(effectiveTimeout).ConfigureAwait(false);
        }
    }

    private async ValueTask EnqueueSlowAsync(PipelineEnvelope envelope, CancellationToken ct)
    {
        try
        {
            await _channel.Writer.WriteAsync(envelope, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            ApplicationLogMessages.PipelineEnqueueAfterClose(_logger, envelope.Message.DeviceId);
        }
    }

    private async Task RunConsumerAsync()
    {
        var reader = _channel.Reader;
        var envelopes = new List<PipelineEnvelope>(_batchSize);
        var recordsToInsert = new List<BarcodeRecord>(_batchSize);
        var ticksPerMs = Stopwatch.Frequency / 1000.0;

        try
        {
            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                envelopes.Clear();

                if (!reader.TryRead(out var first))
                {
                    continue;
                }

                envelopes.Add(first);

                if (envelopes.Count < _batchSize)
                {
                    var deadlineTicks = Stopwatch.GetTimestamp() + (long)(_flushIntervalMs * ticksPerMs);

                    while (envelopes.Count < _batchSize)
                    {
                        while (envelopes.Count < _batchSize && reader.TryRead(out var next))
                        {
                            envelopes.Add(next);
                        }

                        if (envelopes.Count >= _batchSize || reader.Completion.IsCompleted)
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

                await ProcessBatchAsync(envelopes, recordsToInsert).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.PipelineFatalError(_logger, ex);
        }
    }

    private async Task ProcessBatchAsync(
        List<PipelineEnvelope> envelopes,
        List<BarcodeRecord> recordsToInsert)
    {
        recordsToInsert.Clear();

        for (var i = 0; i < envelopes.Count; i++)
        {
            var envelope = envelopes[i];
            var msg = envelope.Message;
            var receivedAt = msg.ReceivedAt == default ? DateTimeOffset.UtcNow : msg.ReceivedAt;
            var rawHex = msg.RawBytes is { Length: > 0 } ? Convert.ToHexString(msg.RawBytes) : null;

            try
            {
                if (_runtimeRegistry.TryCheckDuplicate(
                        msg.DeviceId,
                        msg.Barcode,
                        msg.IsNoRead,
                        receivedAt,
                        out var networkZone))
                {
                    await WriteLogSafeAsync(new DeviceLogWriteEntry(
                        msg.DeviceId,
                        EventLogLevels.Info,
                        "DEDUP",
                        $"防抖去重窗口内忽略重复条码：{msg.Barcode}",
                        receivedAt,
                        rawHex)).ConfigureAwait(false);
                    continue;
                }

                _runtimeRegistry.RecordDeviceProcessedBarcode(
                    msg.DeviceId,
                    msg.Barcode,
                    msg.IsNoRead,
                    receivedAt);

                recordsToInsert.Add(new BarcodeRecord
                {
                    EventUuid = envelope.EventUuid,
                    DeviceId = msg.DeviceId,
                    NetworkZone = networkZone,
                    Barcode = msg.Barcode,
                    RawPayload = msg.RawPayload,
                    IsNoRead = msg.IsNoRead,
                    ReceivedAt = receivedAt
                });

                var skipNoReadForSqlServer = _runtimeConfigService?.Current.SqlServerSkipNoRead
                    ?? _sqlServerOptions.Value.SkipNoRead;

                if (_sqlServerDispatcher is { IsEnabled: true } &&
                    (!msg.IsNoRead || !skipNoReadForSqlServer))
                {
                    var deviceConfig = _runtimeRegistry.GetDeviceConfig(msg.DeviceId);
                    var effectiveWindow = _runtimeRegistry.GetEffectiveDedupWindow(msg.DeviceId);
                    var effectiveDedupSeconds = effectiveWindow > TimeSpan.Zero
                        ? (int)Math.Ceiling(effectiveWindow.TotalSeconds)
                        : 0;

                    var traceRecord = new PanelTraceRecord
                    {
                        Id = envelope.EventUuid,
                        MainEqpId = deviceConfig?.MainEqpId ?? string.Empty,
                        MainEqpName = deviceConfig?.MainEqpName ?? string.Empty,
                        SubEqpId = deviceConfig?.DeviceId ?? msg.DeviceId,
                        SubEqpName = deviceConfig?.DeviceName ?? msg.DeviceId,
                        DateTime = receivedAt,
                        LotId = deviceConfig?.DefaultLotId ?? string.Empty,
                        PanelId = msg.Barcode,
                        SliceType = deviceConfig?.SliceType ?? string.Empty,
                        TraceType = string.IsNullOrWhiteSpace(deviceConfig?.TraceType) ? "TrackIn" : deviceConfig.TraceType,
                        EffectiveDedupWindowSeconds = effectiveDedupSeconds
                    };

                    await _sqlServerDispatcher.EnqueueAsync(traceRecord, CancellationToken.None).ConfigureAwait(false);
                }

                var level = msg.IsNoRead ? EventLogLevels.Warn : EventLogLevels.Info;
                var logMessage = msg.IsNoRead
                    ? $"未读码(NoRead)：{msg.Barcode}"
                    : $"采码成功：{msg.Barcode}";

                await WriteLogSafeAsync(new DeviceLogWriteEntry(
                    msg.DeviceId,
                    level,
                    "BARCODE",
                    logMessage,
                    receivedAt,
                    rawHex)).ConfigureAwait(false);

                _broadcaster.Publish(new RealtimeLogEvent
                {
                    Kind = RealtimeLogKinds.Barcode,
                    DeviceId = msg.DeviceId,
                    NetworkZone = networkZone,
                    Level = level,
                    Category = "BARCODE",
                    Message = logMessage,
                    Barcode = msg.Barcode,
                    RawPayload = msg.RawPayload,
                    RawHex = rawHex,
                    IsNoRead = msg.IsNoRead,
                    OccurredAt = receivedAt
                });
            }
            catch (Exception ex)
            {
                ApplicationLogMessages.PipelineItemProcessingFailed(_logger, msg.DeviceId, ex);
            }
        }

        if (recordsToInsert.Count == 0)
        {
            return;
        }

        try
        {
            await _barcodeRepository.InsertBatchAsync(recordsToInsert, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception dbEx)
        {
            ApplicationLogMessages.PipelineDatabaseInsertFailed(_logger, recordsToInsert.Count, dbEx);

            var fallbackSucceeded = false;
            try
            {
                await _fallbackSpoolStore.AppendBatchAsync(recordsToInsert, CancellationToken.None).ConfigureAwait(false);
                fallbackSucceeded = true;
            }
            catch (Exception spoolEx)
            {
                ApplicationLogMessages.PipelineFallbackSpoolFailed(_logger, recordsToInsert.Count, spoolEx);
            }

            var alertTime = DateTimeOffset.UtcNow;
            var alertMessage = fallbackSucceeded
                ? $"数据库批量写入失败（{recordsToInsert.Count} 条），已降级写入本地兜底暂存文件等待自动补传：{dbEx.Message}"
                : $"数据库批量写入失败且本地兜底写入异常（{recordsToInsert.Count} 条）：{dbEx.Message}";

            await WriteLogSafeAsync(new DeviceLogWriteEntry(
                "SYSTEM",
                EventLogLevels.Error,
                EventLogCategories.Fallback,
                alertMessage,
                alertTime)).ConfigureAwait(false);

            _broadcaster.Publish(new RealtimeLogEvent
            {
                Kind = RealtimeLogKinds.Event,
                DeviceId = "SYSTEM",
                NetworkZone = string.Empty,
                Level = EventLogLevels.Error,
                Category = EventLogCategories.Fallback,
                Message = alertMessage,
                OccurredAt = alertTime
            });
        }
    }

    private async ValueTask WriteLogSafeAsync(DeviceLogWriteEntry entry)
    {
        try
        {
            await _deviceLogWriter.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Local file logging failures must never stall or abort ingestion.
        }
    }

    private readonly record struct PipelineEnvelope(string EventUuid, ReaderMessage Message);
}

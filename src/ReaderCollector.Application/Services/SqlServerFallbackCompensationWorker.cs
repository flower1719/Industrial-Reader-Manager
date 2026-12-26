using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class SqlServerFallbackCompensationWorker : BackgroundService, ISqlServerFallbackCompensationService
{
    private readonly IExternalTraceSink _sink;
    private readonly ISqlServerFallbackSpoolStore _spoolStore;
    private readonly ILogQueryService _logQueryService;
    private readonly IOptions<SqlServerSinkOptions> _options;
    private readonly ILogger<SqlServerFallbackCompensationWorker> _logger;
    private readonly IRuntimeDatabaseConfigService? _runtimeConfigService;

    private readonly SemaphoreSlim _runGate = new(1, 1);

    public SqlServerFallbackCompensationWorker(
        IExternalTraceSink sink,
        ISqlServerFallbackSpoolStore spoolStore,
        ILogQueryService logQueryService,
        IOptions<SqlServerSinkOptions> options,
        ILogger<SqlServerFallbackCompensationWorker> logger,
        IRuntimeDatabaseConfigService? runtimeConfigService = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _spoolStore = spoolStore ?? throw new ArgumentNullException(nameof(spoolStore));
        _logQueryService = logQueryService ?? throw new ArgumentNullException(nameof(logQueryService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _runtimeConfigService = runtimeConfigService;
    }

    public Task<long> GetPendingCountAsync(CancellationToken ct = default) =>
        _spoolStore.GetPendingRecordCountAsync(ct);

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var isEnabled = _sink.IsEnabled &&
                (_runtimeConfigService is null || _runtimeConfigService.Current.SqlServerEnabled);
            if (!isEnabled)
            {
                return 0;
            }

            var pendingFiles = await _spoolStore.ListPendingFilesAsync(ct).ConfigureAwait(false);
            if (pendingFiles.Count == 0)
            {
                return 0;
            }

            var (healthy, reason) = await _sink.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!healthy)
            {
                ApplicationLogMessages.SqlServerFallbackSinkUnhealthy(_logger, pendingFiles.Count, reason);
                return 0;
            }

            var configuredBatchSize = _runtimeConfigService?.Current.SqlServerBatchSize ?? _options.Value.BatchSize;
            var chunkSize = configuredBatchSize > 0 ? configuredBatchSize : 100;
            var totalInserted = 0;

            for (var fileIndex = 0; fileIndex < pendingFiles.Count; fileIndex++)
            {
                ct.ThrowIfCancellationRequested();

                var pendingFile = pendingFiles[fileIndex];
                var records = await _spoolStore.ReadFileAsync(pendingFile.FilePath, ct).ConfigureAwait(false);
                if (records.Count == 0)
                {
                    await _spoolStore.DeleteFileAsync(pendingFile.FilePath, ct).ConfigureAwait(false);
                    continue;
                }

                var processedOffset = 0;
                var fileInserted = 0;
                var fileFailed = false;

                while (processedOffset < records.Count)
                {
                    ct.ThrowIfCancellationRequested();

                    var count = Math.Min(chunkSize, records.Count - processedOffset);
                    var chunk = new List<PanelTraceRecord>(count);
                    for (var i = 0; i < count; i++)
                    {
                        chunk.Add(records[processedOffset + i]);
                    }

                    try
                    {
                        var result = await _sink
                            .InsertBatchAsync(chunk, dedupWindowSeconds: 0, isReplay: true, ct)
                            .ConfigureAwait(false);
                        result.EnsureAllAttempted(count);
                        fileInserted += result.InsertedCount;
                        totalInserted += result.InsertedCount;
                        processedOffset += count;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        fileFailed = true;
                        ApplicationLogMessages.SqlServerFallbackReplayFailed(
                            _logger,
                            pendingFile.FileName,
                            processedOffset,
                            records.Count,
                            ex);

                        var remainingCount = records.Count - processedOffset;
                        var remaining = new List<PanelTraceRecord>(remainingCount);
                        for (var i = processedOffset; i < records.Count; i++)
                        {
                            remaining.Add(records[i]);
                        }

                        try
                        {
                            await _spoolStore
                                .RewriteRemainingAsync(pendingFile.FilePath, remaining, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        catch (Exception rewriteEx)
                        {
                            ApplicationLogMessages.SqlServerFallbackRewriteFailed(_logger, pendingFile.FileName, rewriteEx);
                        }

                        break;
                    }
                }

                if (fileFailed)
                {
                    break;
                }

                await _spoolStore.DeleteFileAsync(pendingFile.FilePath, ct).ConfigureAwait(false);
                ApplicationLogMessages.SqlServerFallbackFileRecovered(_logger, pendingFile.FileName, records.Count, fileInserted);

                await _logQueryService.RecordAuditAsync(
                    $"SQL Server 本地兜底补传恢复完成：文件 {pendingFile.FileName} 共处理 {records.Count} 条过站记录（幂等新增入库 {fileInserted} 条），已清理暂存文件。",
                    EventLogLevels.Info,
                    "SYSTEM",
                    EventLogCategories.SqlServer,
                    ct).ConfigureAwait(false);
            }

            return totalInserted;
        }
        finally
        {
            _runGate.Release();
        }
    }

    public override void Dispose()
    {
        _runGate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSeconds = _options.Value.FallbackScanIntervalSeconds > 0
            ? _options.Value.FallbackScanIntervalSeconds
            : 30;

        ApplicationLogMessages.SqlServerFallbackWorkerStarted(_logger, intervalSeconds);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ApplicationLogMessages.SqlServerFallbackCycleFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }
}

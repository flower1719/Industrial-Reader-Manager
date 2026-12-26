using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class FallbackCompensationWorker : BackgroundService, IFallbackCompensationService
{
    private const int ReplayChunkSize = 200;

    private readonly IFallbackSpoolStore _spoolStore;
    private readonly IDatabaseHealthProbe _dbHealthProbe;
    private readonly IBarcodeRepository _barcodeRepository;
    private readonly ILogQueryService _logQueryService;
    private readonly IOptions<CollectorOptions> _options;
    private readonly ILogger<FallbackCompensationWorker> _logger;

    private readonly SemaphoreSlim _runGate = new(1, 1);

    public FallbackCompensationWorker(
        IFallbackSpoolStore spoolStore,
        IDatabaseHealthProbe dbHealthProbe,
        IBarcodeRepository barcodeRepository,
        ILogQueryService logQueryService,
        IOptions<CollectorOptions> options,
        ILogger<FallbackCompensationWorker> logger)
    {
        _spoolStore = spoolStore ?? throw new ArgumentNullException(nameof(spoolStore));
        _dbHealthProbe = dbHealthProbe ?? throw new ArgumentNullException(nameof(dbHealthProbe));
        _barcodeRepository = barcodeRepository ?? throw new ArgumentNullException(nameof(barcodeRepository));
        _logQueryService = logQueryService ?? throw new ArgumentNullException(nameof(logQueryService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<long> GetPendingCountAsync(CancellationToken ct = default) =>
        _spoolStore.GetPendingRecordCountAsync(ct);

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pendingFiles = await _spoolStore.ListPendingFilesAsync(ct).ConfigureAwait(false);
            if (pendingFiles.Count == 0)
            {
                return 0;
            }

            var (healthy, reason) = await _dbHealthProbe.CheckWritableAsync(ct).ConfigureAwait(false);
            if (!healthy)
            {
                ApplicationLogMessages.FallbackDbUnhealthy(_logger, pendingFiles.Count, reason);
                return 0;
            }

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

                    var chunkCount = Math.Min(ReplayChunkSize, records.Count - processedOffset);
                    var chunk = new List<BarcodeRecord>(chunkCount);
                    for (var i = 0; i < chunkCount; i++)
                    {
                        chunk.Add(records[processedOffset + i]);
                    }

                    try
                    {
                        var inserted = await _barcodeRepository
                            .InsertBatchIdempotentAsync(chunk, ct)
                            .ConfigureAwait(false);
                        fileInserted += inserted;
                        totalInserted += inserted;
                        processedOffset += chunkCount;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        fileFailed = true;
                        ApplicationLogMessages.FallbackReplayFailed(
                            _logger,
                            pendingFile.FileName,
                            processedOffset,
                            records.Count,
                            ex);

                        var remainingCount = records.Count - processedOffset;
                        var remaining = new List<BarcodeRecord>(remainingCount);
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
                            ApplicationLogMessages.FallbackRewriteFailed(_logger, pendingFile.FileName, rewriteEx);
                        }

                        break;
                    }
                }

                if (fileFailed)
                {
                    break;
                }

                await _spoolStore.DeleteFileAsync(pendingFile.FilePath, ct).ConfigureAwait(false);
                ApplicationLogMessages.FallbackFileRecovered(_logger, pendingFile.FileName, records.Count, fileInserted);

                await _logQueryService.RecordAuditAsync(
                    $"本地兜底补传完成：文件 {pendingFile.FileName} 共处理 {records.Count} 条记录（幂等新增入库 {fileInserted} 条），已清理暂存文件。",
                    EventLogLevels.Info,
                    "SYSTEM",
                    EventLogCategories.Fallback,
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

        ApplicationLogMessages.FallbackWorkerStarted(_logger, intervalSeconds);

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
                    ApplicationLogMessages.FallbackCycleFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }
}

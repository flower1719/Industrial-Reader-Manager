using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class RetentionMaintenanceWorker : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CycleInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetentionRunInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan DedupMaxRetention = TimeSpan.FromHours(24);

    private readonly IAuthService _authService;
    private readonly IBarcodeRepository _barcodeRepository;
    private readonly IEventLogRepository _eventLogRepository;
    private readonly IDeviceLogWriter _deviceLogWriter;
    private readonly IOptions<CollectorOptions> _options;
    private readonly ILogger<RetentionMaintenanceWorker> _logger;
    private readonly IBarcodeDeduplicator? _deduplicator;
    private readonly IRuntimeDatabaseConfigService? _runtimeConfigService;

    private DateTimeOffset _lastRetentionRunUtc = DateTimeOffset.MinValue;

    public RetentionMaintenanceWorker(
        IAuthService authService,
        IBarcodeRepository barcodeRepository,
        IEventLogRepository eventLogRepository,
        IDeviceLogWriter deviceLogWriter,
        IOptions<CollectorOptions> options,
        ILogger<RetentionMaintenanceWorker> logger,
        IBarcodeDeduplicator? deduplicator = null,
        IRuntimeDatabaseConfigService? runtimeConfigService = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _barcodeRepository = barcodeRepository ?? throw new ArgumentNullException(nameof(barcodeRepository));
        _eventLogRepository = eventLogRepository ?? throw new ArgumentNullException(nameof(eventLogRepository));
        _deviceLogWriter = deviceLogWriter ?? throw new ArgumentNullException(nameof(deviceLogWriter));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _deduplicator = deduplicator;
        _runtimeConfigService = runtimeConfigService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken).ConfigureAwait(false);
            await RunCycleAsync(stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(CycleInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunCycleAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        try
        {
            var nowUtc = DateTimeOffset.UtcNow;

            var purgedSessions = _authService.PurgeExpiredSessions();
            if (purgedSessions > 0)
            {
                ApplicationLogMessages.ExpiredSessionsPurged(_logger, purgedSessions);
            }

            if (_deduplicator is not null)
            {
                var purgedDedup = _deduplicator.PurgeExpired(nowUtc, DedupMaxRetention);
                if (purgedDedup > 0)
                {
                    ApplicationLogMessages.ExpiredDedupEntriesPurged(_logger, purgedDedup);
                }
            }

            if (nowUtc - _lastRetentionRunUtc < RetentionRunInterval)
            {
                return;
            }

            var opts = _options.Value;
            var configuredDbDays = _runtimeConfigService?.Current.SqliteRetentionDays ?? opts.DbRetentionDays;
            var configuredLogDays = _runtimeConfigService?.Current.LogRetentionDays ?? opts.LogRetentionDays;
            var dbRetentionDays = configuredDbDays > 0 ? configuredDbDays : 90;
            var logRetentionDays = configuredLogDays > 0 ? configuredLogDays : 30;

            var cutoff = nowUtc.AddDays(-dbRetentionDays);
            var deletedBarcodes = await _barcodeRepository.PurgeOlderThanAsync(cutoff, ct).ConfigureAwait(false);
            var deletedEvents = await _eventLogRepository.PurgeOlderThanAsync(cutoff, ct).ConfigureAwait(false);

            _deviceLogWriter.PurgeOldDirectories(logRetentionDays);

            _lastRetentionRunUtc = nowUtc;
            ApplicationLogMessages.RetentionCleanupCompleted(
                _logger,
                deletedBarcodes,
                deletedEvents,
                dbRetentionDays,
                logRetentionDays);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.RetentionCleanupFailed(_logger, ex);
        }
    }
}

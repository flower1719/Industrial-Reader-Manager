using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Protocol;
using ReaderCollector.Protocol.Framing;

namespace ReaderCollector.Application.Services;

public sealed class DeviceSessionManager : IDeviceManagementService, IHostedService, IDisposable
{
    private const int MaxBatchProbeConcurrency = 20;
    private static readonly TimeSpan PerClientStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PipelineDrainTimeout = TimeSpan.FromSeconds(10);

    private readonly DeviceRuntimeRegistry _registry;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IBarcodeRepository _barcodeRepository;
    private readonly IEventLogRepository _eventLogRepository;
    private readonly IConfigSnapshotStore _snapshotStore;
    private readonly IDeviceLogWriter _deviceLogWriter;
    private readonly ICodeReaderProtocolFactory _protocolFactory;
    private readonly IBarcodeIngestionPipeline _pipeline;
    private readonly IRealtimeLogBroadcaster _broadcaster;
    private readonly ILogQueryService _logQueryService;
    private readonly ILogger<DeviceSessionManager> _logger;

    private readonly SemaphoreSlim _createGate = new(1, 1);
    private readonly CancellationTokenSource _hostStoppingCts = new();
    private int _stopping;

    public DeviceSessionManager(
        DeviceRuntimeRegistry registry,
        IDeviceRepository deviceRepository,
        IBarcodeRepository barcodeRepository,
        IEventLogRepository eventLogRepository,
        IConfigSnapshotStore snapshotStore,
        IDeviceLogWriter deviceLogWriter,
        ICodeReaderProtocolFactory protocolFactory,
        IBarcodeIngestionPipeline pipeline,
        IRealtimeLogBroadcaster broadcaster,
        ILogQueryService logQueryService,
        ILogger<DeviceSessionManager> logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _barcodeRepository = barcodeRepository ?? throw new ArgumentNullException(nameof(barcodeRepository));
        _eventLogRepository = eventLogRepository ?? throw new ArgumentNullException(nameof(eventLogRepository));
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
        _deviceLogWriter = deviceLogWriter ?? throw new ArgumentNullException(nameof(deviceLogWriter));
        _protocolFactory = protocolFactory ?? throw new ArgumentNullException(nameof(protocolFactory));
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _broadcaster = broadcaster ?? throw new ArgumentNullException(nameof(broadcaster));
        _logQueryService = logQueryService ?? throw new ArgumentNullException(nameof(logQueryService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var devices = await _deviceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyDictionary<string, DeviceDailyStats>? todayStats = null;
        try
        {
            var todayStart = new DateTimeOffset(DateTime.Today, DateTimeOffset.Now.Offset);
            var tomorrowStart = todayStart.AddDays(1);
            todayStats = await _barcodeRepository
                .GetTodayStatsAsync(todayStart, tomorrowStart, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ApplicationLogMessages.TodayStatsLoadFailed(_logger, ex);
        }

        var connectionTimes = await _deviceRepository.GetConnectionTimesAsync(ct: cancellationToken).ConfigureAwait(false);
        var enabledContexts = new List<DeviceRuntimeContext>();
        for (var i = 0; i < devices.Count; i++)
        {
            var config = devices[i];
            var context = new DeviceRuntimeContext(config, connectionTimes.GetValueOrDefault(config.DeviceId));
            if (todayStats is not null && todayStats.TryGetValue(config.DeviceId, out var stats))
            {
                context.LoadDailyStats(stats);
            }

            _registry.AddOrUpdate(config.DeviceId, context);
            if (config.IsEnabled)
            {
                enabledContexts.Add(context);
            }
        }

        ApplicationLogMessages.SessionManagerStarting(_logger, enabledContexts.Count, devices.Count);

        if (enabledContexts.Count > 0)
        {
            var startTasks = new Task[enabledContexts.Count];
            for (var i = 0; i < enabledContexts.Count; i++)
            {
                var ctx = enabledContexts[i];
                startTasks[i] = StartContextIsolatedAsync(ctx);
            }

            await Task.WhenAll(startTasks).ConfigureAwait(false);
        }

        await SaveConfigSnapshotSafeAsync(devices).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0)
        {
            try
            {
                await _hostStoppingCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        var contexts = _registry.Values.ToArray();
        ApplicationLogMessages.SessionManagerStopping(_logger, contexts.Length);

        if (contexts.Length > 0)
        {
            var stopTasks = new Task[contexts.Length];
            for (var i = 0; i < contexts.Length; i++)
            {
                var ctx = contexts[i];
                stopTasks[i] = StopContextGuardedAsync(ctx);
            }

            await Task.WhenAll(stopTasks).ConfigureAwait(false);
        }

        await _pipeline.CompleteAndDrainAsync(PipelineDrainTimeout).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DeviceSnapshot>> GetAllSnapshotsAsync(
        string? networkZone = null,
        ReaderConnectionState? state = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var zoneFilter = string.IsNullOrWhiteSpace(networkZone) ? null : networkZone.Trim();
        var results = new List<DeviceSnapshot>(_registry.Count);

        foreach (var context in _registry.Values)
        {
            var snapshot = context.ToSnapshot();
            if (zoneFilter is not null &&
                !string.Equals(snapshot.NetworkZone, zoneFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (state.HasValue && snapshot.State != state.Value)
            {
                continue;
            }

            results.Add(snapshot);
        }

        results.Sort(static (a, b) =>
        {
            var zoneCmp = StringComparer.OrdinalIgnoreCase.Compare(a.NetworkZone, b.NetworkZone);
            return zoneCmp != 0
                ? zoneCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.DeviceId, b.DeviceId);
        });

        return Task.FromResult<IReadOnlyList<DeviceSnapshot>>(results);
    }

    public Task<DeviceSnapshot?> GetSnapshotAsync(string deviceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (_registry.TryGet(deviceId, out var context) && context is not null)
        {
            return Task.FromResult<DeviceSnapshot?>(context.ToSnapshot());
        }

        return Task.FromResult<DeviceSnapshot?>(null);
    }

    public async Task<DeviceConfig?> GetConfigAsync(string deviceId, CancellationToken ct = default)
    {
        if (_registry.TryGet(deviceId, out var context) && context is not null)
        {
            return context.Config;
        }

        return await _deviceRepository.GetByIdAsync(deviceId, ct).ConfigureAwait(false);
    }

    public async Task<DeviceSnapshot> CreateDeviceAsync(
        DeviceUpsertModel model,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var config = ValidateAndNormalizeUpsertModel(model, fixedDeviceId: null, createdAt: now, updatedAt: now);

        DeviceRuntimeContext context;
        await _createGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_registry.ContainsKey(config.DeviceId) ||
                await _deviceRepository.ExistsAsync(config.DeviceId, ct).ConfigureAwait(false))
            {
                throw new DeviceConflictException($"设备编号 '{config.DeviceId}' 已存在。");
            }

            await _deviceRepository.InsertAsync(config, ct).ConfigureAwait(false);
            context = new DeviceRuntimeContext(config);
            _registry.AddOrUpdate(config.DeviceId, context);
        }
        finally
        {
            _createGate.Release();
        }

        await context.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!context.IsDeleted)
            {
                if (config.IsEnabled && Volatile.Read(ref _stopping) == 0)
                {
                    await StartClientLockedAsync(context).ConfigureAwait(false);
                }
                else
                {
                    context.SetState(ReaderConnectionState.Disabled, "已禁用");
                }
            }
        }
        finally
        {
            context.Gate.Release();
        }

        await SaveConfigSnapshotSafeAsync().ConfigureAwait(false);
        await _logQueryService.RecordAuditAsync(
            $"操作员({NormalizeOperatorIp(operatorIp)})新增设备 {config.DeviceId}（{config.DeviceName}，{config.Host}:{config.Port}，区域：{config.NetworkZone}，协议：{config.ProtocolKey}）。",
            EventLogLevels.Info,
            config.DeviceId,
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return context.ToSnapshot();
    }

    public async Task<DeviceSnapshot> UpdateDeviceAsync(
        string deviceId,
        DeviceUpsertModel model,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);

        var context = await ResolveExistingContextAsync(deviceId, ct).ConfigureAwait(false);
        if (context is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var canonicalId = context.Config.DeviceId;
        if (!string.IsNullOrWhiteSpace(model.DeviceId) &&
            !string.Equals(model.DeviceId.Trim(), canonicalId, StringComparison.OrdinalIgnoreCase))
        {
            throw new DeviceValidationException($"请求体设备编号 '{model.DeviceId}' 与路径设备编号 '{canonicalId}' 不一致。");
        }

        var updatedConfig = ValidateAndNormalizeUpsertModel(
            model,
            fixedDeviceId: canonicalId,
            createdAt: context.Config.CreatedAt,
            updatedAt: DateTimeOffset.UtcNow);

        await UpdateExistingContextCoreAsync(context, updatedConfig, ct).ConfigureAwait(false);
        await SaveConfigSnapshotSafeAsync().ConfigureAwait(false);

        await _logQueryService.RecordAuditAsync(
            $"操作员({NormalizeOperatorIp(operatorIp)})更新并热重载设备 {updatedConfig.DeviceId}（{updatedConfig.DeviceName}，{updatedConfig.Host}:{updatedConfig.Port}，启用：{updatedConfig.IsEnabled}，忽略 NR：{updatedConfig.IgnoreNoRead}）。",
            EventLogLevels.Info,
            updatedConfig.DeviceId,
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return context.ToSnapshot();
    }

    public async Task<bool> DeleteDeviceAsync(
        string deviceId,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        var trimmedId = deviceId.Trim();
        if (_registry.TryGet(trimmedId, out var context) && context is not null)
        {
            string canonicalId;
            bool deletedFromDb;

            await context.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (context.IsDeleted)
                {
                    return false;
                }

                canonicalId = context.Config.DeviceId;
                context.IsDeleted = true;
                await StopAndDisposeClientLockedAsync(context).ConfigureAwait(false);
                deletedFromDb = await _deviceRepository.DeleteAsync(canonicalId, ct).ConfigureAwait(false);
                _registry.TryRemove(canonicalId, out _);
            }
            finally
            {
                context.Gate.Release();
            }

            await SaveConfigSnapshotSafeAsync().ConfigureAwait(false);
            await _logQueryService.RecordAuditAsync(
                $"操作员({NormalizeOperatorIp(operatorIp)})删除设备 {canonicalId}。",
                EventLogLevels.Info,
                canonicalId,
                EventLogCategories.Audit,
                ct).ConfigureAwait(false);

            return deletedFromDb;
        }

        var deleted = await _deviceRepository.DeleteAsync(trimmedId, ct).ConfigureAwait(false);
        if (deleted)
        {
            await SaveConfigSnapshotSafeAsync().ConfigureAwait(false);
            await _logQueryService.RecordAuditAsync(
                $"操作员({NormalizeOperatorIp(operatorIp)})删除设备 {trimmedId}。",
                EventLogLevels.Info,
                trimmedId,
                EventLogCategories.Audit,
                ct).ConfigureAwait(false);
        }

        return deleted;
    }

    public async Task<DeviceSnapshot> SetEnabledAsync(
        string deviceId,
        bool enabled,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        var context = await ResolveExistingContextAsync(deviceId, ct).ConfigureAwait(false);
        if (context is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        DeviceConfig updatedConfig;
        await context.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (context.IsDeleted)
            {
                throw new DeviceNotFoundException(deviceId);
            }

            updatedConfig = context.Config with
            {
                IsEnabled = enabled,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            await _deviceRepository.UpdateAsync(updatedConfig, ct).ConfigureAwait(false);
            context.UpdateConfig(updatedConfig);

            if (enabled)
            {
                if (context.ActiveClient is null && Volatile.Read(ref _stopping) == 0)
                {
                    await StartClientLockedAsync(context).ConfigureAwait(false);
                }
            }
            else
            {
                await StopAndDisposeClientLockedAsync(context).ConfigureAwait(false);
                context.SetState(ReaderConnectionState.Disabled, "手动禁用");
                PublishSyntheticStateEvent(updatedConfig, ReaderConnectionState.Disabled, "手动禁用");
            }
        }
        finally
        {
            context.Gate.Release();
        }

        await SaveConfigSnapshotSafeAsync().ConfigureAwait(false);
        await _logQueryService.RecordAuditAsync(
            $"操作员({NormalizeOperatorIp(operatorIp)}){(enabled ? "启用" : "禁用")}设备 {updatedConfig.DeviceId}。",
            EventLogLevels.Info,
            updatedConfig.DeviceId,
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return context.ToSnapshot();
    }

    public async Task<bool> ReconnectDeviceAsync(
        string deviceId,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        var context = await ResolveExistingContextAsync(deviceId, ct).ConfigureAwait(false);
        if (context is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        string canonicalId;
        await context.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (context.IsDeleted)
            {
                throw new DeviceNotFoundException(deviceId);
            }

            canonicalId = context.Config.DeviceId;
            if (!context.Config.IsEnabled)
            {
                return false;
            }

            if (context.ActiveClient is not null)
            {
                await context.ActiveClient.ReconnectAsync(ct).ConfigureAwait(false);
            }
            else if (Volatile.Read(ref _stopping) == 0)
            {
                await StartClientLockedAsync(context).ConfigureAwait(false);
            }
        }
        finally
        {
            context.Gate.Release();
        }

        await _logQueryService.RecordAuditAsync(
            $"操作员({NormalizeOperatorIp(operatorIp)})触发设备 {canonicalId} 手动重连。",
            EventLogLevels.Info,
            canonicalId,
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return true;
    }

    public async Task<ReaderProbeResult> ProbeDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        var config = await GetConfigAsync(deviceId, ct).ConfigureAwait(false);
        if (config is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        return await ProbeConfigAsync(config, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BatchProbeItem>> ProbeBatchAsync(
        string? networkZone = null,
        IReadOnlyList<string>? deviceIds = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<DeviceConfig> allConfigs;
        if (_registry.Count > 0)
        {
            var list = new List<DeviceConfig>(_registry.Count);
            foreach (var context in _registry.Values)
            {
                list.Add(context.Config);
            }

            allConfigs = list;
        }
        else
        {
            allConfigs = await _deviceRepository.GetAllAsync(ct).ConfigureAwait(false);
        }

        var zoneFilter = string.IsNullOrWhiteSpace(networkZone) ? null : networkZone.Trim();
        HashSet<string>? idFilter = null;
        if (deviceIds is { Count: > 0 })
        {
            idFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < deviceIds.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(deviceIds[i]))
                {
                    idFilter.Add(deviceIds[i].Trim());
                }
            }
        }

        var targets = new List<DeviceConfig>();
        for (var i = 0; i < allConfigs.Count; i++)
        {
            var cfg = allConfigs[i];
            if (zoneFilter is not null &&
                !string.Equals(cfg.NetworkZone, zoneFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (idFilter is not null && !idFilter.Contains(cfg.DeviceId))
            {
                continue;
            }

            targets.Add(cfg);
        }

        targets.Sort(static (a, b) =>
        {
            var zoneCmp = StringComparer.OrdinalIgnoreCase.Compare(a.NetworkZone, b.NetworkZone);
            return zoneCmp != 0
                ? zoneCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.DeviceId, b.DeviceId);
        });

        if (targets.Count == 0)
        {
            return Array.Empty<BatchProbeItem>();
        }

        var results = new BatchProbeItem[targets.Count];
        using var concurrencyGate = new SemaphoreSlim(MaxBatchProbeConcurrency, MaxBatchProbeConcurrency);
        var tasks = new Task[targets.Count];

        for (var i = 0; i < targets.Count; i++)
        {
            var index = i;
            var cfg = targets[i];
            tasks[i] = Task.Run(async () =>
            {
                await concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ReaderProbeResult probeResult;
                    try
                    {
                        probeResult = await ProbeConfigAsync(cfg, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        probeResult = new ReaderProbeResult(
                            ReaderProbeStatus.UnknownError,
                            0,
                            $"{cfg.Host}:{cfg.Port}",
                            $"探测异常：{ex.Message}");
                    }

                    results[index] = new BatchProbeItem(
                        cfg.DeviceId,
                        cfg.DeviceName,
                        cfg.NetworkZone,
                        cfg.Host,
                        cfg.Port,
                        cfg.LocalBindIp,
                        probeResult);
                }
                finally
                {
                    concurrencyGate.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    public Task<IReadOnlyList<DeviceConfig>> ExportDevicesAsync(CancellationToken ct = default) =>
        _deviceRepository.GetAllAsync(ct);

    public async Task<DeviceImportResult> ImportDevicesAsync(
        IReadOnlyList<DeviceUpsertModel> devices,
        bool overwriteExisting = false,
        string operatorIp = "system",
        CancellationToken ct = default)
    {
        if (devices is null || devices.Count == 0)
        {
            return new DeviceImportResult(0, 0, 0, Array.Empty<string>());
        }

        var imported = 0;
        var updated = 0;
        var failed = 0;
        var errors = new List<string>();

        for (var i = 0; i < devices.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var model = devices[i];
            var displayId = string.IsNullOrWhiteSpace(model?.DeviceId) ? "<未填写>" : model.DeviceId.Trim();

            try
            {
                var now = DateTimeOffset.UtcNow;
                var validated = ValidateAndNormalizeUpsertModel(model!, fixedDeviceId: null, createdAt: now, updatedAt: now);

                var existingContext = await ResolveExistingContextAsync(validated.DeviceId, ct).ConfigureAwait(false);
                if (existingContext is not null)
                {
                    if (!overwriteExisting)
                    {
                        failed++;
                        errors.Add($"第 {i + 1} 条（{validated.DeviceId}）：设备编号已存在且未开启覆盖导入。");
                        continue;
                    }

                    var configToUpdate = validated with
                    {
                        DeviceId = existingContext.Config.DeviceId,
                        CreatedAt = existingContext.Config.CreatedAt,
                        UpdatedAt = now
                    };

                    await UpdateExistingContextCoreAsync(existingContext, configToUpdate, ct).ConfigureAwait(false);
                    updated++;
                }
                else
                {
                    DeviceRuntimeContext newContext;
                    await _createGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_registry.ContainsKey(validated.DeviceId) ||
                            await _deviceRepository.ExistsAsync(validated.DeviceId, ct).ConfigureAwait(false))
                        {
                            if (!overwriteExisting)
                            {
                                failed++;
                                errors.Add($"第 {i + 1} 条（{validated.DeviceId}）：设备编号已存在且未开启覆盖导入。");
                                continue;
                            }

                            var racedContext = await ResolveExistingContextAsync(validated.DeviceId, ct).ConfigureAwait(false);
                            if (racedContext is not null)
                            {
                                var racedUpdate = validated with
                                {
                                    DeviceId = racedContext.Config.DeviceId,
                                    CreatedAt = racedContext.Config.CreatedAt,
                                    UpdatedAt = now
                                };
                                await UpdateExistingContextCoreAsync(racedContext, racedUpdate, ct).ConfigureAwait(false);
                                updated++;
                                continue;
                            }
                        }

                        await _deviceRepository.InsertAsync(validated, ct).ConfigureAwait(false);
                        newContext = new DeviceRuntimeContext(validated);
                        _registry.AddOrUpdate(validated.DeviceId, newContext);
                    }
                    finally
                    {
                        _createGate.Release();
                    }

                    await newContext.Gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (!newContext.IsDeleted)
                        {
                            if (validated.IsEnabled && Volatile.Read(ref _stopping) == 0)
                            {
                                await StartClientLockedAsync(newContext).ConfigureAwait(false);
                            }
                            else
                            {
                                newContext.SetState(ReaderConnectionState.Disabled, "已禁用");
                            }
                        }
                    }
                    finally
                    {
                        newContext.Gate.Release();
                    }

                    imported++;
                }
            }
            catch (DeviceValidationException ex)
            {
                failed++;
                errors.Add($"第 {i + 1} 条（{displayId}）：{ex.Message}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                errors.Add($"第 {i + 1} 条（{displayId}）：导入失败 - {ex.Message}");
            }
        }

        if (imported > 0 || updated > 0)
        {
            await SaveConfigSnapshotSafeAsync().ConfigureAwait(false);
        }

        await _logQueryService.RecordAuditAsync(
            $"操作员({NormalizeOperatorIp(operatorIp)})批量导入设备配置完成：新增 {imported} 台，覆盖更新 {updated} 台，失败 {failed} 台。",
            failed > 0 ? EventLogLevels.Warn : EventLogLevels.Info,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        return new DeviceImportResult(imported, updated, failed, errors);
    }

    public string GetDeviceNetworkZone(string deviceId) =>
        _registry.GetDeviceNetworkZone(deviceId);

    public bool TryCheckDuplicate(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt,
        out string networkZone) =>
        _registry.TryCheckDuplicate(deviceId, barcode, isNoRead, receivedAt, out networkZone);

    public void RecordDeviceProcessedBarcode(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt) =>
        _registry.RecordDeviceProcessedBarcode(deviceId, barcode, isNoRead, receivedAt);

    public void RecordDeviceError(string deviceId) =>
        _registry.RecordDeviceError(deviceId);

    public void Dispose()
    {
        _hostStoppingCts.Dispose();
        _createGate.Dispose();
    }

    private async Task UpdateExistingContextCoreAsync(
        DeviceRuntimeContext context,
        DeviceConfig updatedConfig,
        CancellationToken ct)
    {
        await context.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (context.IsDeleted)
            {
                throw new DeviceNotFoundException(updatedConfig.DeviceId);
            }

            var previous = context.Config;
            await _deviceRepository.UpdateAsync(updatedConfig, ct).ConfigureAwait(false);
            context.UpdateConfig(updatedConfig);

            // This flag is read by the ingestion pipeline, not by the TCP client.
            if (context.ActiveClient is not null && previous.IgnoreNoRead != updatedConfig.IgnoreNoRead &&
                updatedConfig == (previous with { IgnoreNoRead = updatedConfig.IgnoreNoRead, UpdatedAt = updatedConfig.UpdatedAt }))
            {
                return;
            }

            await StopAndDisposeClientLockedAsync(context).ConfigureAwait(false);

            if (updatedConfig.IsEnabled && Volatile.Read(ref _stopping) == 0)
            {
                await StartClientLockedAsync(context).ConfigureAwait(false);
            }
            else
            {
                context.SetState(ReaderConnectionState.Disabled, "已禁用");
                PublishSyntheticStateEvent(updatedConfig, ReaderConnectionState.Disabled, "已禁用");
            }
        }
        finally
        {
            context.Gate.Release();
        }
    }

    private async Task<DeviceRuntimeContext?> ResolveExistingContextAsync(string deviceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        var trimmed = deviceId.Trim();
        if (_registry.TryGet(trimmed, out var context) && context is not null)
        {
            return context;
        }

        var fromDb = await _deviceRepository.GetByIdAsync(trimmed, ct).ConfigureAwait(false);
        if (fromDb is null)
        {
            return null;
        }

        var times = await _deviceRepository.GetConnectionTimesAsync(fromDb.DeviceId, ct).ConfigureAwait(false);
        var created = new DeviceRuntimeContext(fromDb, times.GetValueOrDefault(fromDb.DeviceId));
        if (_registry.TryAdd(fromDb.DeviceId, created))
        {
            return created;
        }

        return _registry.TryGet(fromDb.DeviceId, out var existing) ? existing : created;
    }

    private async Task StartContextIsolatedAsync(DeviceRuntimeContext context)
    {
        try
        {
            await context.Gate.WaitAsync(_hostStoppingCts.Token).ConfigureAwait(false);
            try
            {
                if (!context.IsDeleted && context.Config.IsEnabled && Volatile.Read(ref _stopping) == 0)
                {
                    await StartClientLockedAsync(context).ConfigureAwait(false);
                }
            }
            finally
            {
                context.Gate.Release();
            }
        }
        catch (OperationCanceledException) when (_hostStoppingCts.IsCancellationRequested)
        {
            // Host is shutting down.
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.DeviceStartFailed(_logger, context.Config.DeviceId, ex);
        }
    }

    private async Task StopContextGuardedAsync(DeviceRuntimeContext context)
    {
        using var stopCts = new CancellationTokenSource(PerClientStopTimeout);
        var lockTaken = false;
        try
        {
            await context.Gate.WaitAsync(stopCts.Token).ConfigureAwait(false);
            lockTaken = true;
            await StopAndDisposeClientLockedAsync(context, stopCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.DeviceStopFailed(_logger, context.Config.DeviceId, ex);
        }
        finally
        {
            if (lockTaken)
            {
                context.Gate.Release();
            }
        }
    }

    private async Task StartClientLockedAsync(DeviceRuntimeContext context)
    {
        await StopAndDisposeClientLockedAsync(context).ConfigureAwait(false);

        var config = context.Config;
        ICodeReaderClient? client = null;

        try
        {
            client = _protocolFactory.Create(config.ToProtocolOptions());

            var capturedClient = client;
            Func<ReaderMessage, ValueTask> onMessage = msg => OnClientMessageReceivedAsync(msg);
            Func<ReaderStateChangedEvent, ValueTask> onStateChanged = evt =>
                OnClientStateChangedAsync(context, capturedClient, evt);
            Func<ReaderProtocolErrorEvent, ValueTask> onProtocolError = evt =>
                OnClientProtocolErrorAsync(context, capturedClient, evt);

            client.MessageReceived += onMessage;
            client.StateChanged += onStateChanged;
            client.ProtocolError += onProtocolError;

            context.ActiveSubscription = new ActiveClientSubscription(onMessage, onStateChanged, onProtocolError);
            context.ActiveClient = client;
            context.SetState(ReaderConnectionState.Connecting, "正在建立连接");

            await client.StartAsync(_hostStoppingCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.DeviceStartFailed(_logger, config.DeviceId, ex);

            if (client is not null)
            {
                DetachSubscription(client, context.ActiveSubscription);
                context.ActiveClient = null;
                context.ActiveSubscription = null;
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore secondary dispose failures.
                }
            }

            context.SetState(ReaderConnectionState.Faulted, $"启动失败：{ex.Message}");
            context.IncrementErrorCount();

            await PersistAndBroadcastDeviceEventSafeAsync(
                config.DeviceId,
                config.NetworkZone,
                EventLogLevels.Error,
                EventLogCategories.Connection,
                $"设备客户端启动失败：{ex.Message}",
                RealtimeLogKinds.State,
                ReaderConnectionState.Faulted,
                DateTimeOffset.UtcNow).ConfigureAwait(false);
        }
    }

    private async Task StopAndDisposeClientLockedAsync(
        DeviceRuntimeContext context,
        CancellationToken cancellationToken = default)
    {
        var client = context.ActiveClient;
        var subscription = context.ActiveSubscription;

        context.ActiveClient = null;
        context.ActiveSubscription = null;

        if (client is null)
        {
            return;
        }

        DetachSubscription(client, subscription);

        try
        {
            using var linkedCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();
            linkedCts.CancelAfter(PerClientStopTimeout);

            await client.StopAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.DeviceStopFailed(_logger, context.Config.DeviceId, ex);
        }

        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.DeviceStopFailed(_logger, context.Config.DeviceId, ex);
        }
    }

    private static void DetachSubscription(ICodeReaderClient client, ActiveClientSubscription? subscription)
    {
        if (subscription is null)
        {
            return;
        }

        client.MessageReceived -= subscription.OnMessage;
        client.StateChanged -= subscription.OnStateChanged;
        client.ProtocolError -= subscription.OnProtocolError;
    }

    private async ValueTask OnClientMessageReceivedAsync(ReaderMessage message)
    {
        try
        {
            await _pipeline.EnqueueAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.ClientCallbackFailed(_logger, message.DeviceId, "MessageReceived", ex);
        }
    }

    private async ValueTask OnClientStateChangedAsync(
        DeviceRuntimeContext context,
        ICodeReaderClient sourceClient,
        ReaderStateChangedEvent evt)
    {
        try
        {
            var occurredAt = evt.OccurredAt == default ? DateTimeOffset.UtcNow : evt.OccurredAt;
            if (Volatile.Read(ref _stopping) != 0 ||
                !context.TryApplyClientState(sourceClient, evt, occurredAt, out var times, out var timesChanged))
            {
                return;
            }

            var reason = evt.Reason ?? string.Empty;
            if (timesChanged)
            {
                var config = context.Config;
                try
                {
                    await _deviceRepository.SaveConnectionTimesAsync(config.DeviceId, config.CreatedAt, times).ConfigureAwait(false);
                }
                catch (Exception dbEx)
                {
                    // Keep the live state and event stream available during a local database failure.
                    ApplicationLogMessages.ClientCallbackFailed(_logger, evt.DeviceId, "SaveConnectionTimes", dbEx);
                }
            }

            if (evt.CurrentState == ReaderConnectionState.Faulted)
            {
                context.IncrementErrorCount();
            }

            var networkZone = context.Config.NetworkZone;
            var level = evt.CurrentState switch
            {
                ReaderConnectionState.Faulted => EventLogLevels.Error,
                ReaderConnectionState.Disconnected or ReaderConnectionState.Reconnecting => EventLogLevels.Warn,
                _ => EventLogLevels.Info
            };

            var message = string.IsNullOrWhiteSpace(reason)
                ? $"连接状态变更：{evt.PreviousState} -> {evt.CurrentState}"
                : $"连接状态变更：{evt.PreviousState} -> {evt.CurrentState}（{reason}）";

            await PersistAndBroadcastDeviceEventSafeAsync(
                evt.DeviceId,
                networkZone,
                level,
                EventLogCategories.Connection,
                message,
                RealtimeLogKinds.State,
                evt.CurrentState,
                occurredAt,
                times).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.ClientCallbackFailed(_logger, evt.DeviceId, "StateChanged", ex);
        }
    }

    private async ValueTask OnClientProtocolErrorAsync(
        DeviceRuntimeContext context,
        ICodeReaderClient sourceClient,
        ReaderProtocolErrorEvent evt)
    {
        try
        {
            if (!ReferenceEquals(context.ActiveClient, sourceClient))
            {
                return;
            }

            var occurredAt = evt.OccurredAt == default ? DateTimeOffset.UtcNow : evt.OccurredAt;
            context.IncrementErrorCount();

            var networkZone = context.Config.NetworkZone;
            var message = string.IsNullOrWhiteSpace(evt.ErrorCode)
                ? evt.Message
                : $"[{evt.ErrorCode}] {evt.Message}";

            await PersistAndBroadcastDeviceEventSafeAsync(
                evt.DeviceId,
                networkZone,
                EventLogLevels.Error,
                EventLogCategories.Protocol,
                message,
                RealtimeLogKinds.Event,
                state: null,
                occurredAt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.ClientCallbackFailed(_logger, evt.DeviceId, "ProtocolError", ex);
        }
    }

    private async Task PersistAndBroadcastDeviceEventSafeAsync(
        string deviceId,
        string networkZone,
        string level,
        string category,
        string message,
        string realtimeKind,
        ReaderConnectionState? state,
        DateTimeOffset occurredAt,
        DeviceConnectionTimes? connectionTimes = null)
    {
        var eventRecord = new DeviceEventRecord
        {
            DeviceId = deviceId,
            NetworkZone = networkZone,
            Level = level,
            Category = category,
            Message = message,
            OccurredAt = occurredAt
        };

        try
        {
            await _eventLogRepository.InsertAsync(eventRecord, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception dbEx)
        {
            ApplicationLogMessages.DeviceEventDbInsertFailed(_logger, deviceId, category, dbEx);
        }

        try
        {
            await _deviceLogWriter.WriteAsync(
                new DeviceLogWriteEntry(deviceId, level, category, message, occurredAt),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Local file logging error must never escape client callbacks.
        }

        _broadcaster.Publish(new RealtimeLogEvent
        {
            Kind = realtimeKind,
            DeviceId = deviceId,
            NetworkZone = networkZone,
            Level = level,
            Category = category,
            Message = message,
            State = state,
            ConnectionTimes = connectionTimes,
            OccurredAt = occurredAt
        });
    }

    private void PublishSyntheticStateEvent(DeviceConfig config, ReaderConnectionState state, string reason)
    {
        _broadcaster.Publish(new RealtimeLogEvent
        {
            Kind = RealtimeLogKinds.State,
            DeviceId = config.DeviceId,
            NetworkZone = config.NetworkZone,
            Level = EventLogLevels.Info,
            Category = EventLogCategories.Connection,
            Message = $"连接状态变更：{state}（{reason}）",
            State = state,
            OccurredAt = DateTimeOffset.UtcNow
        });
    }

    private async Task<ReaderProbeResult> ProbeConfigAsync(DeviceConfig config, CancellationToken ct)
    {
        var ephemeralClient = _protocolFactory.Create(config.ToProtocolOptions());
        try
        {
            return await ephemeralClient.ProbeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ephemeralClient.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task SaveConfigSnapshotSafeAsync(IReadOnlyList<DeviceConfig>? preloaded = null)
    {
        try
        {
            var devices = preloaded ?? await _deviceRepository.GetAllAsync(CancellationToken.None).ConfigureAwait(false);
            await _snapshotStore.SaveDevicesSnapshotAsync(devices, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLogMessages.ConfigSnapshotSaveFailed(_logger, ex);
        }
    }

    private DeviceConfig ValidateAndNormalizeUpsertModel(
        DeviceUpsertModel model,
        string? fixedDeviceId,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        if (model is null)
        {
            throw new DeviceValidationException("设备配置不能为空。");
        }

        var deviceId = (fixedDeviceId ?? model.DeviceId ?? string.Empty).Trim();
        ValidateDeviceId(deviceId);

        var deviceName = (model.DeviceName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(deviceName))
        {
            throw new DeviceValidationException("设备名称不能为空。");
        }

        if (deviceName.Length > 128)
        {
            throw new DeviceValidationException("设备名称长度不能超过 128 个字符。");
        }

        var networkZone = string.IsNullOrWhiteSpace(model.NetworkZone) ? "默认区域" : model.NetworkZone.Trim();
        if (networkZone.Length > 64)
        {
            throw new DeviceValidationException("所属网络区域长度不能超过 64 个字符。");
        }

        var requestedProtocol = string.IsNullOrWhiteSpace(model.ProtocolKey)
            ? ProtocolKeys.GenericTcpClient
            : model.ProtocolKey.Trim();
        var canonicalProtocol = ResolveSupportedProtocol(requestedProtocol);
        if (canonicalProtocol is null)
        {
            throw new DeviceValidationException($"不支持的设备协议类型 '{requestedProtocol}'。");
        }

        var host = (model.Host ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(host))
        {
            throw new DeviceValidationException("设备主机地址（IP 或域名）不能为空。");
        }

        if (host.Length > 255 || host.Any(char.IsWhiteSpace))
        {
            throw new DeviceValidationException("设备主机地址格式无效，不能包含空白字符或超过 255 个字符。");
        }

        if (model.Port < 1 || model.Port > 65535)
        {
            throw new DeviceValidationException("端口号必须在 1 到 65535 之间。");
        }

        var localBindIp = (model.LocalBindIp ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(localBindIp) && !IPAddress.TryParse(localBindIp, out _))
        {
            throw new DeviceValidationException($"本地出口网卡绑定 IP '{localBindIp}' 格式无效。");
        }

        if (model.ConnectTimeoutMs < 0)
        {
            throw new DeviceValidationException("连接超时时间(ConnectTimeoutMs)不能为负数。");
        }

        if (model.FrameTimeoutMs < 0)
        {
            throw new DeviceValidationException("无分隔符帧超时时间(FrameTimeoutMs)不能为负数。");
        }

        if (model.DedupWindowMs < 0)
        {
            throw new DeviceValidationException("防抖去重窗口(DedupWindowMs)不能为负数。");
        }

        if (model.DedupWindowSeconds < -1 || model.DedupWindowSeconds > 86400)
        {
            throw new DeviceValidationException("秒级去重窗口(DedupWindowSeconds)必须在 -1 到 86400 之间（-1 表示跟随全局配置，0 表示关闭）。");
        }

        var mainEqpId = (model.MainEqpId ?? string.Empty).Trim();
        if (mainEqpId.Length > 64)
        {
            throw new DeviceValidationException("主设备编号(MainEqpId)长度不能超过 64 个字符。");
        }

        var mainEqpName = (model.MainEqpName ?? string.Empty).Trim();
        if (mainEqpName.Length > 128)
        {
            throw new DeviceValidationException("主设备名称(MainEqpName)长度不能超过 128 个字符。");
        }

        var defaultLotId = (model.DefaultLotId ?? string.Empty).Trim();
        if (defaultLotId.Length > 64)
        {
            throw new DeviceValidationException("默认批次号(DefaultLotId)长度不能超过 64 个字符。");
        }

        var sliceType = (model.SliceType ?? string.Empty).Trim();
        if (sliceType.Length > 64)
        {
            throw new DeviceValidationException("切片类型(SliceType)长度不能超过 64 个字符。");
        }

        var traceType = NormalizeAndValidateTraceType(model.TraceType);

        if (model.KeepAliveTimeMs < 0)
        {
            throw new DeviceValidationException("TCP KeepAlive 空闲时间(KeepAliveTimeMs)不能为负数。");
        }

        if (model.KeepAliveIntervalMs < 0)
        {
            throw new DeviceValidationException("TCP KeepAlive 探测间隔(KeepAliveIntervalMs)不能为负数。");
        }

        if (model.MaxReconnectDelayMs < 0)
        {
            throw new DeviceValidationException("最大重连退避时间(MaxReconnectDelayMs)不能为负数。");
        }

        var encodingName = NormalizeAndValidateEncoding(model.EncodingName);
        var encoding = FramePatternParser.ResolveEncoding(encodingName);

        var noReadTokens = (model.NoReadTokens ?? string.Empty).Trim().Replace('，', ',');
        if (model.IgnoreNoRead && FramePatternParser.ParseNoReadTokens(noReadTokens).Length == 0)
        {
            throw new DeviceValidationException("开启忽略 NR 时，请填写读码器返回的无码关键字，例如 NoRead,NR。");
        }

        var headerPrefix = model.HeaderPrefix ?? string.Empty;
        var tailDelimiter = model.TailDelimiter ?? string.Empty;
        try
        {
            _ = FramePatternParser.ParseBytes(headerPrefix, encoding);
            _ = FramePatternParser.ParseBytes(tailDelimiter, encoding);
        }
        catch (ArgumentException ex)
        {
            throw new DeviceValidationException($"帧头/帧尾配置无效：{ex.Message}");
        }

        var remark = (model.Remark ?? string.Empty).Trim();
        if (remark.Length > 500)
        {
            throw new DeviceValidationException("备注长度不能超过 500 个字符。");
        }

        return new DeviceConfig
        {
            DeviceId = deviceId,
            DeviceName = deviceName,
            NetworkZone = networkZone,
            ProtocolKey = canonicalProtocol,
            Host = host,
            Port = model.Port,
            LocalBindIp = localBindIp,
            IsEnabled = model.IsEnabled,
            ConnectTimeoutMs = model.ConnectTimeoutMs == 0 ? 5000 : model.ConnectTimeoutMs,
            HeaderPrefix = headerPrefix,
            TailDelimiter = tailDelimiter,
            EncodingName = encodingName,
            NoReadTokens = noReadTokens,
            IgnoreNoRead = model.IgnoreNoRead,
            FrameTimeoutMs = model.FrameTimeoutMs == 0 ? 50 : model.FrameTimeoutMs,
            DedupWindowMs = model.DedupWindowMs,
            DedupWindowSeconds = model.DedupWindowSeconds,
            MainEqpId = mainEqpId,
            MainEqpName = mainEqpName,
            DefaultLotId = defaultLotId,
            SliceType = sliceType,
            TraceType = traceType,
            KeepAliveTimeMs = model.KeepAliveTimeMs == 0 ? 15000 : model.KeepAliveTimeMs,
            KeepAliveIntervalMs = model.KeepAliveIntervalMs == 0 ? 5000 : model.KeepAliveIntervalMs,
            MaxReconnectDelayMs = model.MaxReconnectDelayMs == 0 ? 10000 : model.MaxReconnectDelayMs,
            Remark = remark,
            CreatedAt = createdAt == default ? updatedAt : createdAt,
            UpdatedAt = updatedAt
        };
    }

    private string? ResolveSupportedProtocol(string protocolKey)
    {
        foreach (var supported in _protocolFactory.SupportedProtocols)
        {
            if (string.Equals(supported, protocolKey, StringComparison.OrdinalIgnoreCase))
            {
                return supported;
            }
        }

        return null;
    }

    private static void ValidateDeviceId(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            throw new DeviceValidationException("设备编号不能为空。");
        }

        if (deviceId.Length > 64)
        {
            throw new DeviceValidationException("设备编号长度不能超过 64 个字符。");
        }

        if (string.Equals(deviceId, "SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            throw new DeviceValidationException("设备编号不能使用系统保留名称 'SYSTEM'。");
        }

        if (deviceId.Contains("..", StringComparison.Ordinal) ||
            deviceId.StartsWith('.') ||
            deviceId.EndsWith('.'))
        {
            throw new DeviceValidationException("设备编号不能以点号开头/结尾或包含 '..'。");
        }

        for (var i = 0; i < deviceId.Length; i++)
        {
            var ch = deviceId[i];
            if (char.IsControl(ch) ||
                char.IsWhiteSpace(ch) ||
                ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                throw new DeviceValidationException($"设备编号包含非法字符 '{ch}'。");
            }
        }
    }

    private static string NormalizeAndValidateTraceType(string? traceType)
    {
        var value = traceType?.Trim();
        if (string.IsNullOrEmpty(value) || value.Equals("TrackIn", StringComparison.OrdinalIgnoreCase))
        {
            return "TrackIn";
        }

        if (value.Equals("TrackOut", StringComparison.OrdinalIgnoreCase))
        {
            return "TrackOut";
        }

        throw new DeviceValidationException("追踪类型（TraceType）仅支持 TrackIn 或 TrackOut。");
    }

    private static string NormalizeAndValidateEncoding(string? encodingName)
    {
        if (string.IsNullOrWhiteSpace(encodingName))
        {
            return "ASCII";
        }

        var trimmed = encodingName.Trim();
        if (string.Equals(trimmed, "ASCII", StringComparison.OrdinalIgnoreCase))
        {
            return "ASCII";
        }

        if (string.Equals(trimmed, "UTF-8", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "UTF8", StringComparison.OrdinalIgnoreCase))
        {
            return "UTF-8";
        }

        throw new DeviceValidationException($"不支持的字符编码 '{trimmed}'，仅支持 ASCII 或 UTF-8。");
    }

    private static string NormalizeOperatorIp(string? operatorIp) =>
        string.IsNullOrWhiteSpace(operatorIp) ? "system" : operatorIp.Trim();
}

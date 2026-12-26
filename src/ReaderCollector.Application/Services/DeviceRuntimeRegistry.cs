using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Services;

public sealed class DeviceRuntimeRegistry
{
    private readonly ConcurrentDictionary<string, DeviceRuntimeContext> _contexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly IBarcodeDeduplicator _deduplicator;
    private readonly IOptions<CollectorOptions> _collectorOptions;
    private readonly IRuntimeDatabaseConfigService? _runtimeConfigService;
    private volatile CachedGlobalDedupOptions? _cachedGlobalOptions;

    public DeviceRuntimeRegistry(
        IBarcodeDeduplicator? deduplicator = null,
        IOptions<CollectorOptions>? collectorOptions = null,
        IRuntimeDatabaseConfigService? runtimeConfigService = null)
    {
        _deduplicator = deduplicator ?? new SlidingWindowBarcodeDeduplicator();
        _collectorOptions = collectorOptions ?? Microsoft.Extensions.Options.Options.Create(new CollectorOptions());
        _runtimeConfigService = runtimeConfigService;
    }

    public ICollection<DeviceRuntimeContext> Values => _contexts.Values;

    public int Count => _contexts.Count;

    public bool ContainsKey(string deviceId) =>
        !string.IsNullOrWhiteSpace(deviceId) && _contexts.ContainsKey(deviceId);

    public bool TryGet(string deviceId, out DeviceRuntimeContext? context)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            context = null;
            return false;
        }

        return _contexts.TryGetValue(deviceId, out context);
    }

    public bool TryAdd(string deviceId, DeviceRuntimeContext context) =>
        _contexts.TryAdd(deviceId, context);

    public void AddOrUpdate(string deviceId, DeviceRuntimeContext context) =>
        _contexts[deviceId] = context;

    public bool TryRemove(string deviceId, out DeviceRuntimeContext? context) =>
        _contexts.TryRemove(deviceId, out context);

    public DeviceConfig? GetDeviceConfig(string deviceId)
    {
        if (TryGet(deviceId, out var context) && context is not null)
        {
            return context.Config;
        }

        return null;
    }

    public string GetDeviceNetworkZone(string deviceId)
    {
        if (TryGet(deviceId, out var context) && context is not null)
        {
            return context.Config.NetworkZone;
        }

        return string.Empty;
    }

    public TimeSpan GetEffectiveDedupWindow(string deviceId)
    {
        var config = GetDeviceConfig(deviceId);
        return _deduplicator.ResolveEffectiveWindow(config, GetEffectiveCollectorOptions());
    }

    public bool TryCheckDuplicate(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt,
        out string networkZone)
    {
        DeviceConfig? config = null;
        if (TryGet(deviceId, out var context) && context is not null)
        {
            config = context.Config;
            networkZone = config.NetworkZone;
        }
        else
        {
            networkZone = string.Empty;
        }

        if (isNoRead || string.IsNullOrEmpty(barcode))
        {
            return false;
        }

        var window = _deduplicator.ResolveEffectiveWindow(config, GetEffectiveCollectorOptions());
        if (window <= TimeSpan.Zero)
        {
            return false;
        }

        var accepted = _deduplicator.TryAccept(deviceId, barcode, isNoRead, receivedAt, window);
        if (!accepted)
        {
            context?.IncrementDuplicateCount();
            return true;
        }

        return false;
    }

    private CollectorOptions GetEffectiveCollectorOptions()
    {
        if (_runtimeConfigService is null)
        {
            return _collectorOptions.Value;
        }

        var dynamicSeconds = Math.Max(0, _runtimeConfigService.Current.GlobalIngestDedupWindowSeconds);
        var baseOptions = _collectorOptions.Value;
        if (dynamicSeconds == baseOptions.IngestDedupWindowSeconds)
        {
            return baseOptions;
        }

        var cached = _cachedGlobalOptions;
        if (cached is not null && cached.GlobalSeconds == dynamicSeconds)
        {
            return cached.Options;
        }

        var effective = new CollectorOptions { IngestDedupWindowSeconds = dynamicSeconds };
        _cachedGlobalOptions = new CachedGlobalDedupOptions(dynamicSeconds, effective);
        return effective;
    }

    private sealed record CachedGlobalDedupOptions(int GlobalSeconds, CollectorOptions Options);

    public void RecordDeviceProcessedBarcode(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt)
    {
        if (TryGet(deviceId, out var context) && context is not null)
        {
            context.RecordProcessedBarcode(barcode, isNoRead, receivedAt);
        }
    }

    public void RecordDeviceError(string deviceId)
    {
        if (TryGet(deviceId, out var context) && context is not null)
        {
            context.IncrementErrorCount();
        }
    }
}

public sealed class DeviceRuntimeContext
{
    private readonly Lock _stateLock = new();

    private DeviceConfig _config;
    private ReaderConnectionState _state;
    private string _stateReason;
    private DeviceConnectionTimes _connectionTimes;
    private DateOnly _statsDate;
    private long _todayOkCount;
    private long _todayNoReadCount;
    private long _todayDuplicateCount;
    private long _todayErrorCount;
    private string? _lastBarcode;
    private bool _lastBarcodeIsNoRead;
    private DateTimeOffset? _lastReceivedAt;

    public DeviceRuntimeContext(DeviceConfig config, DeviceConnectionTimes connectionTimes = default)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _state = config.IsEnabled ? ReaderConnectionState.Disconnected : ReaderConnectionState.Disabled;
        _stateReason = config.IsEnabled ? "等待连接" : "已禁用";
        _connectionTimes = connectionTimes;
        _statsDate = DateOnly.FromDateTime(DateTime.Now);
    }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    // Serialise client retirement with state callbacks, without taking Gate inside the protocol loop.
    public ICodeReaderClient? ActiveClient
    {
        get => Volatile.Read(ref _activeClient);
        set
        {
            lock (_stateLock)
            {
                Volatile.Write(ref _activeClient, value);
            }
        }
    }

    private ICodeReaderClient? _activeClient;

    public ActiveClientSubscription? ActiveSubscription { get; set; }

    public bool IsDeleted { get; set; }

    public DeviceConfig Config
    {
        get
        {
            lock (_stateLock)
            {
                return _config;
            }
        }
    }

    public ReaderConnectionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public void UpdateConfig(DeviceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_stateLock)
        {
            _config = config;
        }
    }

    public void SetState(ReaderConnectionState state, string reason)
    {
        lock (_stateLock)
        {
            _state = state;
            _stateReason = reason ?? string.Empty;
        }
    }

    public bool TryApplyClientState(
        ICodeReaderClient client, ReaderStateChangedEvent evt, DateTimeOffset occurredAt,
        out DeviceConnectionTimes times, out bool timesChanged)
    {
        lock (_stateLock)
        {
            times = _connectionTimes;
            timesChanged = false;
            if (!ReferenceEquals(_activeClient, client)) return false;

            if (evt.CurrentState == ReaderConnectionState.Connected && _state != ReaderConnectionState.Connected)
            {
                times = times with { FirstConnectedAt = times.FirstConnectedAt ?? occurredAt, LastConnectedAt = occurredAt };
            }
            else if (_state == ReaderConnectionState.Connected && !evt.IsManualReconnect &&
                     evt.CurrentState is ReaderConnectionState.Reconnecting or ReaderConnectionState.Disconnected or ReaderConnectionState.Faulted)
            {
                // Failed initial attempts and subsequent retries must not move the loss timestamp.
                times = times with { LastDisconnectedAt = occurredAt };
            }

            timesChanged = _connectionTimes != times;
            _connectionTimes = times;
            _state = evt.CurrentState;
            _stateReason = evt.Reason ?? string.Empty;
            return true;
        }
    }

    public void LoadDailyStats(DeviceDailyStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        lock (_stateLock)
        {
            EnsureCurrentDateLocked();
            _todayOkCount = Math.Max(0L, stats.OkCount);
            _todayNoReadCount = Math.Max(0L, stats.NoReadCount);
            _lastBarcode = stats.LastBarcode;
            _lastBarcodeIsNoRead = stats.LastBarcodeIsNoRead;
            _lastReceivedAt = stats.LastReceivedAt;
        }
    }

    public void IncrementDuplicateCount()
    {
        lock (_stateLock)
        {
            EnsureCurrentDateLocked();
            _todayDuplicateCount++;
        }
    }

    public void RecordProcessedBarcode(string barcode, bool isNoRead, DateTimeOffset receivedAt)
    {
        lock (_stateLock)
        {
            EnsureCurrentDateLocked();

            if (isNoRead)
            {
                _todayNoReadCount++;
            }
            else
            {
                _todayOkCount++;
            }

            _lastBarcode = barcode;
            _lastBarcodeIsNoRead = isNoRead;
            _lastReceivedAt = receivedAt;
        }
    }

    public void IncrementErrorCount()
    {
        lock (_stateLock)
        {
            EnsureCurrentDateLocked();
            _todayErrorCount++;
        }
    }

    public DeviceSnapshot ToSnapshot()
    {
        lock (_stateLock)
        {
            EnsureCurrentDateLocked();
            return DeviceSnapshot.Create(
                _config,
                _state,
                _stateReason,
                _lastBarcode,
                _lastBarcodeIsNoRead,
                _lastReceivedAt,
                _todayOkCount,
                _todayNoReadCount,
                _todayDuplicateCount,
                _todayErrorCount,
                _connectionTimes);
        }
    }

    private void EnsureCurrentDateLocked()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_statsDate != today)
        {
            _statsDate = today;
            _todayOkCount = 0;
            _todayNoReadCount = 0;
            _todayDuplicateCount = 0;
            _todayErrorCount = 0;
        }
    }
}

public sealed record ActiveClientSubscription(
    Func<ReaderMessage, ValueTask> OnMessage,
    Func<ReaderStateChangedEvent, ValueTask> OnStateChanged,
    Func<ReaderProtocolErrorEvent, ValueTask> OnProtocolError);

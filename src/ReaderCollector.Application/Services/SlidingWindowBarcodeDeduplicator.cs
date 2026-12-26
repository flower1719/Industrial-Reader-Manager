using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;

namespace ReaderCollector.Application.Services;

public sealed class SlidingWindowBarcodeDeduplicator : IBarcodeDeduplicator
{
    private const int DefaultMaxEntries = 50_000;
    private const int MinMaxEntries = 100;

    private readonly ConcurrentDictionary<DedupKey, DateTimeOffset> _entries = new();
    private readonly Lock _evictLock = new();
    private readonly int _maxEntries;
    private long _maxObservedWindowTicks;

    public SlidingWindowBarcodeDeduplicator(IOptions<CollectorOptions>? options = null)
    {
        var configured = options?.Value.DedupCacheMaxEntries ?? DefaultMaxEntries;
        _maxEntries = Math.Max(MinMaxEntries, configured);
    }

    public int Count => _entries.Count;

    public int MaxEntries => _maxEntries;

    public bool TryAccept(
        string deviceId,
        string barcode,
        bool isNoRead,
        DateTimeOffset receivedAt,
        TimeSpan window)
    {
        if (isNoRead || window <= TimeSpan.Zero || string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrEmpty(barcode))
        {
            return true;
        }

        TrackMaxWindow(window);

        var key = new DedupKey(deviceId.Trim(), barcode);
        while (true)
        {
            if (!_entries.TryGetValue(key, out var existing))
            {
                if (_entries.Count >= _maxEntries)
                {
                    EnforceHardCap(receivedAt);
                }

                if (_entries.TryAdd(key, receivedAt))
                {
                    return true;
                }

                continue;
            }

            if (receivedAt >= existing && (receivedAt - existing) < window)
            {
                return false;
            }

            if (_entries.TryUpdate(key, receivedAt, existing))
            {
                return true;
            }
        }
    }

    public TimeSpan ResolveEffectiveWindow(DeviceConfig? config, CollectorOptions options) =>
        ComputeEffectiveWindow(config, options);

    public static TimeSpan ComputeEffectiveWindow(DeviceConfig? config, CollectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (config is not null)
        {
            if (config.DedupWindowSeconds > 0)
            {
                return TimeSpan.FromSeconds(config.DedupWindowSeconds);
            }

            if (config.DedupWindowSeconds == 0)
            {
                return config.DedupWindowMs > 0
                    ? TimeSpan.FromMilliseconds(config.DedupWindowMs)
                    : TimeSpan.Zero;
            }

            if (config.DedupWindowMs > 0)
            {
                return TimeSpan.FromMilliseconds(config.DedupWindowMs);
            }
        }

        return options.IngestDedupWindowSeconds > 0
            ? TimeSpan.FromSeconds(options.IngestDedupWindowSeconds)
            : TimeSpan.Zero;
    }

    public int PurgeExpired(DateTimeOffset now, TimeSpan maxRetention)
    {
        if (maxRetention < TimeSpan.Zero)
        {
            maxRetention = TimeSpan.Zero;
        }

        var removed = 0;
        foreach (var pair in _entries)
        {
            if ((now - pair.Value) >= maxRetention &&
                _entries.TryRemove(new KeyValuePair<DedupKey, DateTimeOffset>(pair.Key, pair.Value)))
            {
                removed++;
            }
        }

        return removed;
    }

    private void TrackMaxWindow(TimeSpan window)
    {
        var windowTicks = window.Ticks;
        while (true)
        {
            var current = Volatile.Read(ref _maxObservedWindowTicks);
            if (windowTicks <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _maxObservedWindowTicks, windowTicks, current) == current)
            {
                return;
            }
        }
    }

    private void EnforceHardCap(DateTimeOffset now)
    {
        lock (_evictLock)
        {
            if (_entries.Count < _maxEntries)
            {
                return;
            }

            // Phase 1: remove all expired entries using the largest observed active window.
            var observedTicks = Volatile.Read(ref _maxObservedWindowTicks);
            var effectiveMaxWindow = observedTicks > 0
                ? TimeSpan.FromTicks(observedTicks)
                : TimeSpan.FromMinutes(1);
            PurgeExpired(now, effectiveMaxWindow);

            if (_entries.Count < _maxEntries)
            {
                return;
            }

            // Phase 2: still at/above hard cap -> evict oldest 25% by timestamp (at least 1 entry).
            var snapshot = _entries.ToArray();
            if (snapshot.Length < _maxEntries)
            {
                return;
            }

            Array.Sort(snapshot, static (a, b) => a.Value.CompareTo(b.Value));
            var minNeeded = snapshot.Length - _maxEntries + 1;
            var quarter = snapshot.Length / 4;
            var evictCount = Math.Max(1, Math.Max(minNeeded, quarter));

            for (var i = 0; i < evictCount && i < snapshot.Length; i++)
            {
                _entries.TryRemove(snapshot[i]);
            }
        }
    }

    private readonly struct DedupKey : IEquatable<DedupKey>
    {
        public DedupKey(string deviceId, string barcode)
        {
            DeviceId = deviceId;
            Barcode = barcode;
        }

        public string DeviceId { get; }
        public string Barcode { get; }

        public bool Equals(DedupKey other) =>
            StringComparer.OrdinalIgnoreCase.Equals(DeviceId, other.DeviceId) &&
            StringComparer.Ordinal.Equals(Barcode, other.Barcode);

        public override bool Equals(object? obj) => obj is DedupKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(DeviceId),
                StringComparer.Ordinal.GetHashCode(Barcode));
    }
}

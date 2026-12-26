using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;

namespace ReaderCollector.Application.Services;

public sealed class RealtimeLogBroadcaster : IRealtimeLogBroadcaster
{
    private const int SubscriberChannelCapacity = 500;
    private const int DefaultMaxSubscribers = 64;
    private const int HardFieldCharCap = 2048;
    private const string TruncationSuffix = "...[truncated]";

    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private readonly Lock _evictLock = new();
    private readonly ILogger<RealtimeLogBroadcaster> _logger;
    private readonly int _maxSubscribers;
    private readonly int _maxFieldChars;
    private long _sequence;

    public RealtimeLogBroadcaster(
        ILogger<RealtimeLogBroadcaster> logger,
        IOptions<CollectorOptions>? options = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        var opt = options?.Value;
        _maxSubscribers = Math.Max(1, opt?.MaxSseSubscribers ?? DefaultMaxSubscribers);
        var configuredEntryChars = opt is { MaxLogEntryChars: > 0 } ? opt.MaxLogEntryChars : 4096;
        _maxFieldChars = Math.Min(HardFieldCharCap, Math.Max(128, configuredEntryChars));
    }

    public int ActiveSubscriberCount => _subscribers.Count;

    public void Publish(RealtimeLogEvent evt)
    {
        if (evt is null || _subscribers.IsEmpty)
        {
            return;
        }

        var safeEvent = TruncateIfNeeded(evt);

        foreach (var pair in _subscribers)
        {
            var subscriber = pair.Value;
            try
            {
                if (subscriber.Matches(safeEvent))
                {
                    subscriber.Channel.Writer.TryWrite(safeEvent);
                }
            }
            catch
            {
                // Broadcast must never throw or backpressure upstream collectors.
            }
        }
    }

    public async IAsyncEnumerable<RealtimeLogEvent> SubscribeAsync(
        string? deviceId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var filter = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        var subscriberId = Guid.NewGuid();
        var order = Interlocked.Increment(ref _sequence);
        var subscriber = new Subscriber(filter, order);

        _subscribers[subscriberId] = subscriber;
        EnforceMaxSubscribers(subscriberId);

        ApplicationLogMessages.RealtimeSubscriberConnected(_logger, subscriberId, filter ?? "*");

        try
        {
            await foreach (var evt in subscriber.Channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
        finally
        {
            _subscribers.TryRemove(subscriberId, out _);
            subscriber.Channel.Writer.TryComplete();
            ApplicationLogMessages.RealtimeSubscriberDisconnected(_logger, subscriberId);
        }
    }

    private void EnforceMaxSubscribers(Guid protectedSubscriberId)
    {
        if (_subscribers.Count <= _maxSubscribers)
        {
            return;
        }

        lock (_evictLock)
        {
            while (_subscribers.Count > _maxSubscribers)
            {
                Guid? oldestId = null;
                var oldestOrder = long.MaxValue;

                foreach (var pair in _subscribers)
                {
                    if (pair.Key == protectedSubscriberId)
                    {
                        continue;
                    }

                    if (pair.Value.CreatedOrder < oldestOrder)
                    {
                        oldestOrder = pair.Value.CreatedOrder;
                        oldestId = pair.Key;
                    }
                }

                if (oldestId is null)
                {
                    break;
                }

                if (_subscribers.TryRemove(oldestId.Value, out var evicted))
                {
                    evicted.Channel.Writer.TryComplete();
                    ApplicationLogMessages.RealtimeSubscriberEvicted(_logger, oldestId.Value, _maxSubscribers);
                }
            }
        }
    }

    private RealtimeLogEvent TruncateIfNeeded(RealtimeLogEvent evt)
    {
        var msgTooLong = evt.Message is not null && evt.Message.Length > _maxFieldChars;
        var payloadTooLong = evt.RawPayload is not null && evt.RawPayload.Length > _maxFieldChars;
        var hexTooLong = evt.RawHex is not null && evt.RawHex.Length > _maxFieldChars;

        if (!msgTooLong && !payloadTooLong && !hexTooLong)
        {
            return evt;
        }

        return evt with
        {
            Message = msgTooLong ? Truncate(evt.Message!, _maxFieldChars) : (evt.Message ?? string.Empty),
            RawPayload = payloadTooLong ? Truncate(evt.RawPayload!, _maxFieldChars) : evt.RawPayload,
            RawHex = hexTooLong ? Truncate(evt.RawHex!, _maxFieldChars) : evt.RawHex
        };
    }

    private static string Truncate(string value, int maxChars) =>
        string.Concat(value.AsSpan(0, maxChars), TruncationSuffix);

    private sealed class Subscriber
    {
        public Subscriber(string? deviceIdFilter, long createdOrder)
        {
            DeviceIdFilter = deviceIdFilter;
            CreatedOrder = createdOrder;
            Channel = System.Threading.Channels.Channel.CreateBounded<RealtimeLogEvent>(
                new BoundedChannelOptions(SubscriberChannelCapacity)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                });
        }

        public string? DeviceIdFilter { get; }
        public long CreatedOrder { get; }
        public Channel<RealtimeLogEvent> Channel { get; }

        public bool Matches(RealtimeLogEvent evt) =>
            DeviceIdFilter is null ||
            string.Equals(evt.DeviceId, DeviceIdFilter, StringComparison.OrdinalIgnoreCase);
    }
}

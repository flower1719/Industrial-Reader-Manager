using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Services;

public interface IRealtimeLogBroadcaster
{
    int ActiveSubscriberCount => 0;
    void Publish(RealtimeLogEvent evt);
    IAsyncEnumerable<RealtimeLogEvent> SubscribeAsync(string? deviceId, CancellationToken ct);
}

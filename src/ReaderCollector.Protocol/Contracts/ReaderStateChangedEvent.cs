namespace ReaderCollector.Protocol;

public sealed record ReaderStateChangedEvent(
    string DeviceId,
    ReaderConnectionState PreviousState,
    ReaderConnectionState CurrentState,
    string Reason,
    DateTimeOffset OccurredAt)
{
    public bool IsManualReconnect { get; init; }
}

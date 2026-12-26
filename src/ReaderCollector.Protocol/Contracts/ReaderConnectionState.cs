namespace ReaderCollector.Protocol;

public enum ReaderConnectionState
{
    Disabled = 0,
    Disconnected = 1,
    Connecting = 2,
    Connected = 3,
    Reconnecting = 4,
    Faulted = 5
}

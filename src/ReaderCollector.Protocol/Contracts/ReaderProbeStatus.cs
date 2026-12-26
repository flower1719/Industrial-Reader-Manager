namespace ReaderCollector.Protocol;

public enum ReaderProbeStatus
{
    Success = 0,
    DnsFailed = 1,
    NetworkUnreachable = 2,
    HostUnreachable = 3,
    ConnectTimeout = 4,
    ConnectionRefused = 5,
    LocalBindFailed = 6,
    UnknownError = 99
}

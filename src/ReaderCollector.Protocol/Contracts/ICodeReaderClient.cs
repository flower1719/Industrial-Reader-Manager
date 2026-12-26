namespace ReaderCollector.Protocol;

public interface ICodeReaderClient : IAsyncDisposable
{
    string DeviceId { get; }
    string ProtocolKey { get; }
    ReaderConnectionState State { get; }

    event Func<ReaderMessage, ValueTask>? MessageReceived;
    event Func<ReaderStateChangedEvent, ValueTask>? StateChanged;
    event Func<ReaderProtocolErrorEvent, ValueTask>? ProtocolError;

    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    Task ReconnectAsync(CancellationToken cancellationToken);
    Task<bool> SendCommandAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
    Task<ReaderProbeResult> ProbeAsync(CancellationToken cancellationToken);
}

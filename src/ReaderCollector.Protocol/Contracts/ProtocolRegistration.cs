namespace ReaderCollector.Protocol;

public sealed record ProtocolRegistration(
    string ProtocolKey,
    Func<DeviceProtocolOptions, ICodeReaderClient> Factory);

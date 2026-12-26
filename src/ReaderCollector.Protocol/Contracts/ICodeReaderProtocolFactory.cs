namespace ReaderCollector.Protocol;

public interface ICodeReaderProtocolFactory
{
    IReadOnlyCollection<string> SupportedProtocols { get; }
    ICodeReaderClient Create(DeviceProtocolOptions options);
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReaderCollector.Protocol.Tcp;

namespace ReaderCollector.Protocol;

public sealed class CodeReaderProtocolFactory : ICodeReaderProtocolFactory
{
    private readonly Dictionary<string, Func<DeviceProtocolOptions, ICodeReaderClient>> _factories;
    private readonly string[] _supportedProtocols;

    public CodeReaderProtocolFactory(
        ILoggerFactory? loggerFactory = null,
        IEnumerable<ProtocolRegistration>? registrations = null)
    {
        var effectiveLoggerFactory = loggerFactory ?? NullLoggerFactory.Instance;

        _factories = new Dictionary<string, Func<DeviceProtocolOptions, ICodeReaderClient>>(
            StringComparer.OrdinalIgnoreCase)
        {
            [ProtocolKeys.GenericTcpClient] = options =>
                new GenericTcpReaderClient(options, effectiveLoggerFactory.CreateLogger<GenericTcpReaderClient>())
        };

        if (registrations is not null)
        {
            foreach (var registration in registrations)
            {
                ArgumentNullException.ThrowIfNull(registration);
                ArgumentException.ThrowIfNullOrWhiteSpace(registration.ProtocolKey);
                ArgumentNullException.ThrowIfNull(registration.Factory);

                _factories[registration.ProtocolKey.Trim()] = registration.Factory;
            }
        }

        _supportedProtocols = [.. _factories.Keys];
    }

    public IReadOnlyCollection<string> SupportedProtocols => _supportedProtocols;

    public ICodeReaderClient Create(DeviceProtocolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string protocolKey = options.ProtocolKey?.Trim() ?? string.Empty;
        if (protocolKey.Length > 0 && _factories.TryGetValue(protocolKey, out var factory))
        {
            return factory(options);
        }

        throw new NotSupportedException(
            $"Unsupported code reader protocol '{options.ProtocolKey}'. Supported protocols: {string.Join(", ", _supportedProtocols)}.");
    }
}

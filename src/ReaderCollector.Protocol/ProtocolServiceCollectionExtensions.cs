using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ReaderCollector.Protocol;

public static class ProtocolServiceCollectionExtensions
{
    public static IServiceCollection AddReaderCollectorProtocol(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ICodeReaderProtocolFactory>(static sp =>
            new CodeReaderProtocolFactory(
                sp.GetService<ILoggerFactory>(),
                sp.GetServices<ProtocolRegistration>()));

        return services;
    }

    public static IServiceCollection AddCodeReaderProtocol(
        this IServiceCollection services,
        string protocolKey,
        Func<DeviceProtocolOptions, ICodeReaderClient> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocolKey);
        ArgumentNullException.ThrowIfNull(factory);

        services.AddSingleton(new ProtocolRegistration(protocolKey, factory));
        return services;
    }
}

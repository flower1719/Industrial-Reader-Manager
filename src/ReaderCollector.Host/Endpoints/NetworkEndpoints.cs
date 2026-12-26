using ReaderCollector.Application.Ports;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;

namespace ReaderCollector.Host.Endpoints;

public static class NetworkEndpoints
{
    public static IEndpointRouteBuilder MapNetworkEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/network/interfaces", static (INetworkInterfaceProvider networkProvider) =>
        {
            var interfaces = networkProvider.GetAvailableIpv4Interfaces();
            return Results.Json(
                interfaces,
                HostJsonContext.Default.IReadOnlyListNetworkInterfaceInfo,
                statusCode: StatusCodes.Status200OK);
        });

        endpoints.MapGet("/api/protocols", static (ICodeReaderProtocolFactory protocolFactory) =>
        {
            var protocols = protocolFactory.SupportedProtocols;
            return Results.Json(
                protocols,
                HostJsonContext.Default.IReadOnlyCollectionString,
                statusCode: StatusCodes.Status200OK);
        });

        return endpoints;
    }
}

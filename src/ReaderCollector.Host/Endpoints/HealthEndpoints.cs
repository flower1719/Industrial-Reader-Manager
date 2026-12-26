using ReaderCollector.Application.Services;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Endpoints;

public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/health", static async (
            ISystemHealthService healthService,
            CancellationToken ct) =>
        {
            var snapshot = await healthService.GetHealthAsync(ct).ConfigureAwait(false);
            return Results.Json(
                snapshot,
                HostJsonContext.Default.SystemHealthSnapshot,
                statusCode: StatusCodes.Status200OK);
        });

        return endpoints;
    }
}

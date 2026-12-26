using System.Reflection;

namespace ReaderCollector.Host.Endpoints;

public static class StaticUiEndpoints
{
    private const string EmbeddedResourcePrefix = "ReaderCollector.Host.wwwroot.";
    private static readonly Assembly HostAssembly = typeof(StaticUiEndpoints).Assembly;

    public static IEndpointRouteBuilder MapStaticUiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/", static (HttpContext context, ILoggerFactory loggerFactory) =>
            ServeAssetAsync(context, "index.html", "text/html; charset=utf-8", loggerFactory));

        endpoints.MapGet("/index.html", static (HttpContext context, ILoggerFactory loggerFactory) =>
            ServeAssetAsync(context, "index.html", "text/html; charset=utf-8", loggerFactory));

        endpoints.MapGet("/styles.css", static (HttpContext context, ILoggerFactory loggerFactory) =>
            ServeAssetAsync(context, "styles.css", "text/css; charset=utf-8", loggerFactory));

        endpoints.MapGet("/app.js", static (HttpContext context, ILoggerFactory loggerFactory) =>
            ServeAssetAsync(context, "app.js", "application/javascript; charset=utf-8", loggerFactory));

        endpoints.MapGet("/favicon.ico", static () => Results.StatusCode(StatusCodes.Status204NoContent));

        return endpoints;
    }

    private static async Task ServeAssetAsync(
        HttpContext httpContext,
        string fileName,
        string contentType,
        ILoggerFactory loggerFactory)
    {
        var ct = httpContext.RequestAborted;
        var physicalPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", fileName);

        if (File.Exists(physicalPath))
        {
            await using var fileStream = new FileStream(
                physicalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 65536,
                useAsync: true);

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = contentType;
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.ContentLength = fileStream.Length;
            await fileStream.CopyToAsync(httpContext.Response.Body, ct).ConfigureAwait(false);
            return;
        }

        var resourceName = EmbeddedResourcePrefix + fileName;
        await using var embeddedStream = HostAssembly.GetManifestResourceStream(resourceName);
        if (embeddedStream is null)
        {
            var logger = loggerFactory.CreateLogger("ReaderCollector.Host.StaticUiEndpoints");
            HostLogMessages.StaticUiAssetMissing(logger, fileName);
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = contentType;
        httpContext.Response.Headers.CacheControl = "no-cache";
        if (embeddedStream.CanSeek)
        {
            httpContext.Response.ContentLength = embeddedStream.Length;
        }

        await embeddedStream.CopyToAsync(httpContext.Response.Body, ct).ConfigureAwait(false);
    }
}

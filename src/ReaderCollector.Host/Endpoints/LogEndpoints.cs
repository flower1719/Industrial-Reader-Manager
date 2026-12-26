using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Endpoints;

public static class LogEndpoints
{
    private static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(15);

    public static IEndpointRouteBuilder MapLogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/logs/stream", StreamLogsAsync);
        endpoints.MapGet("/api/logs/barcodes", QueryBarcodesAsync);
        endpoints.MapGet("/api/logs/events", QueryEventsAsync);
        endpoints.MapGet("/api/logs/files", ListLogFilesAsync);
        endpoints.MapGet("/api/logs/files/download", DownloadLogFileAsync);

        return endpoints;
    }

    private static async Task StreamLogsAsync(
        HttpContext httpContext,
        IRealtimeLogBroadcaster broadcaster,
        IHostApplicationLifetime appLifetime,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ReaderCollector.Host.LogStream");
        var deviceId = EndpointHelpers.GetOptionalString(httpContext.Request.Query, "deviceId");
        var clientIp = ClientIpHelper.GetClientIp(httpContext);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            httpContext.RequestAborted,
            appLifetime.ApplicationStopping);
        var ct = linkedCts.Token;

        httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = "text/event-stream; charset=utf-8";
        httpContext.Response.Headers.CacheControl = "no-cache";
        httpContext.Response.Headers["X-Accel-Buffering"] = "no";

        HostLogMessages.SseClientConnected(logger, clientIp, deviceId ?? "*");

        try
        {
            await httpContext.Response.WriteAsync(": connected\n\n", ct).ConfigureAwait(false);
            await httpContext.Response.Body.FlushAsync(ct).ConfigureAwait(false);

            await StreamSubscriptionAsync(httpContext.Response, broadcaster, deviceId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal client disconnect or graceful host shutdown.
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            // Client closed TCP stream mid-write.
        }
        finally
        {
            HostLogMessages.SseClientDisconnected(logger, clientIp, deviceId ?? "*");
        }
    }

    private static async Task StreamSubscriptionAsync(
        HttpResponse response,
        IRealtimeLogBroadcaster broadcaster,
        string? deviceId,
        CancellationToken ct)
    {
        // A failed heartbeat can end the response before RequestAborted is signalled.
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var readToken = readCts.Token;
        await using var enumerator = broadcaster.SubscribeAsync(deviceId, readToken).GetAsyncEnumerator(readToken);
        Task<bool>? pendingRead = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                pendingRead ??= enumerator.MoveNextAsync().AsTask();
                if (!pendingRead.IsCompleted)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var heartbeat = Task.Delay(SseKeepAliveInterval, delayCts.Token);
                    if (await Task.WhenAny(pendingRead, heartbeat).ConfigureAwait(false) == heartbeat)
                    {
                        ct.ThrowIfCancellationRequested();
                        await response.WriteAsync(": keepalive\n\n", ct).ConfigureAwait(false);
                        await response.Body.FlushAsync(ct).ConfigureAwait(false);
                        continue; // Keep waiting on the same read across heartbeats.
                    }

                    await delayCts.CancelAsync().ConfigureAwait(false);
                }

                var completed = pendingRead;
                pendingRead = null;
                if (!await completed.ConfigureAwait(false) || ct.IsCancellationRequested)
                {
                    break;
                }

                await WriteSseEventAsync(response, enumerator.Current, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Cancellation is asynchronous. MoveNextAsync must finish before DisposeAsync.
            if (pendingRead is not null)
            {
                await readCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await pendingRead.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (readToken.IsCancellationRequested)
                {
                    // Expected when cancelling an idle subscription.
                }
            }
        }
    }

    private static async Task<IResult> QueryBarcodesAsync(
        HttpContext httpContext,
        ILogQueryService logQueryService,
        CancellationToken ct)
    {
        var query = httpContext.Request.Query;

        if (!EndpointHelpers.TryGetOptionalBool(query, "isNoRead", out var isNoRead))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 isNoRead 必须为 true 或 false。");
        }

        if (!EndpointHelpers.TryGetOptionalDateTimeOffset(query, "from", out var from))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 from 时间格式无效。");
        }

        if (!EndpointHelpers.TryGetOptionalDateTimeOffset(query, "to", out var to))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 to 时间格式无效。");
        }

        if (!EndpointHelpers.TryGetOptionalInt(query, "page", 1, out var page))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 page 必须为整数。");
        }

        if (!EndpointHelpers.TryGetOptionalInt(query, "pageSize", 50, out var pageSize))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 pageSize 必须为整数。");
        }

        var filter = new BarcodeQueryFilter
        {
            NetworkZone = EndpointHelpers.GetOptionalString(query, "networkZone"),
            DeviceId = EndpointHelpers.GetOptionalString(query, "deviceId"),
            Keyword = EndpointHelpers.GetOptionalString(query, "keyword"),
            IsNoRead = isNoRead,
            From = from,
            To = to,
            Page = page,
            PageSize = pageSize
        };

        var result = await logQueryService.QueryBarcodesAsync(filter, ct).ConfigureAwait(false);
        return Results.Json(
            result,
            HostJsonContext.Default.PagedResultBarcodeRecord,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> QueryEventsAsync(
        HttpContext httpContext,
        ILogQueryService logQueryService,
        CancellationToken ct)
    {
        var query = httpContext.Request.Query;

        if (!EndpointHelpers.TryGetOptionalDateTimeOffset(query, "from", out var from))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 from 时间格式无效。");
        }

        if (!EndpointHelpers.TryGetOptionalDateTimeOffset(query, "to", out var to))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 to 时间格式无效。");
        }

        if (!EndpointHelpers.TryGetOptionalInt(query, "page", 1, out var page))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 page 必须为整数。");
        }

        if (!EndpointHelpers.TryGetOptionalInt(query, "pageSize", 50, out var pageSize))
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, "参数 pageSize 必须为整数。");
        }

        var filter = new EventLogQueryFilter
        {
            NetworkZone = EndpointHelpers.GetOptionalString(query, "networkZone"),
            DeviceId = EndpointHelpers.GetOptionalString(query, "deviceId"),
            Category = EndpointHelpers.GetOptionalString(query, "category"),
            Level = EndpointHelpers.GetOptionalString(query, "level"),
            Keyword = EndpointHelpers.GetOptionalString(query, "keyword"),
            From = from,
            To = to,
            Page = page,
            PageSize = pageSize
        };

        var result = await logQueryService.QueryEventsAsync(filter, ct).ConfigureAwait(false);
        return Results.Json(
            result,
            HostJsonContext.Default.PagedResultDeviceEventRecord,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListLogFilesAsync(
        HttpContext httpContext,
        ILogQueryService logQueryService,
        CancellationToken ct)
    {
        var deviceId = EndpointHelpers.GetOptionalString(httpContext.Request.Query, "deviceId");
        var files = await logQueryService.ListLogFilesAsync(deviceId, ct).ConfigureAwait(false);

        return Results.Json(
            files,
            HostJsonContext.Default.IReadOnlyListLogFileEntry,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task DownloadLogFileAsync(
        HttpContext httpContext,
        ILogQueryService logQueryService,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("ReaderCollector.Host.LogDownload");
        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var date = httpContext.Request.Query["date"].FirstOrDefault() ?? string.Empty;
        var name = httpContext.Request.Query["name"].FirstOrDefault() ?? string.Empty;

        string fullPath;
        try
        {
            fullPath = logQueryService.ResolveDownloadFilePath(date, name);
        }
        catch (InvalidLogPathException ex)
        {
            HostLogMessages.LogDownloadBlocked(logger, clientIp, date, name, ex.Message);

            var isTraversal = ContainsPathTraversal(date) || ContainsPathTraversal(name);
            var statusCode = isTraversal
                ? StatusCodes.Status403Forbidden
                : StatusCodes.Status400BadRequest;
            var message = isTraversal
                ? "检测到非法路径穿越字符，拒绝访问日志文件。"
                : ex.Message;

            await EndpointHelpers.WriteErrorAsync(httpContext, statusCode, message, ct).ConfigureAwait(false);
            return;
        }

        if (!File.Exists(fullPath))
        {
            await EndpointHelpers
                .WriteErrorAsync(httpContext, StatusCodes.Status404NotFound, "请求的日志文件不存在。", ct)
                .ConfigureAwait(false);
            return;
        }

        FileStream? fileStream = null;
        try
        {
            fileStream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 65536,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await EndpointHelpers
                .WriteErrorAsync(httpContext, StatusCodes.Status404NotFound, "请求的日志文件不存在。", ct)
                .ConfigureAwait(false);
            return;
        }

        await using (fileStream)
        {
            await logQueryService.RecordAuditAsync(
                $"操作员({clientIp})下载本地日志文件 {date}/{name}。",
                EventLogLevels.Info,
                "SYSTEM",
                EventLogCategories.Audit,
                ct).ConfigureAwait(false);

            var safeFileName = Path.GetFileName(fullPath);
            var disposition = new ContentDispositionHeaderValue("attachment")
            {
                FileName = safeFileName,
                FileNameStar = safeFileName
            };

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "text/plain; charset=utf-8";
            httpContext.Response.Headers.ContentDisposition = disposition.ToString();

            await fileStream.CopyToAsync(httpContext.Response.Body, ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteSseEventAsync(
        HttpResponse response,
        RealtimeLogEvent evt,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(evt, HostJsonContext.Default.RealtimeLogEvent);
        await response.WriteAsync($"event: log\ndata: {json}\n\n", ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool ContainsPathTraversal(string? value) =>
        !string.IsNullOrEmpty(value) &&
        (value.Contains("..", StringComparison.Ordinal) ||
         value.Contains('/', StringComparison.Ordinal) ||
         value.Contains('\\', StringComparison.Ordinal));
}

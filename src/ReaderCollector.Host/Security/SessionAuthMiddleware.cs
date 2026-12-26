using System.Collections.Frozen;
using System.Net;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Security;

public static class ClientIpHelper
{
    public static IPAddress? GetNormalizedRemoteIp(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var remoteIp = context.Connection.RemoteIpAddress;
        return remoteIp is null ? null : CidrNetwork.NormalizeAddress(remoteIp);
    }

    public static string GetClientIp(HttpContext context)
    {
        var remoteIp = GetNormalizedRemoteIp(context);
        return remoteIp is null ? "unknown" : remoteIp.ToString();
    }
}

public sealed class SessionAuthMiddleware
{
    public const string SessionCookieName = "rc_session";
    public const string SessionHeaderName = "X-Session-Token";

    private static readonly FrozenSet<string> PublicPaths = new[]
    {
        "/",
        "/index.html",
        "/styles.css",
        "/app.js",
        "/favicon.ico",
        "/api/health",
        "/api/auth/status",
        "/api/auth/init",
        "/api/auth/login"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly RequestDelegate _next;
    private readonly IAuthService _authService;
    private readonly ILogger<SessionAuthMiddleware> _logger;

    public SessionAuthMiddleware(
        RequestDelegate next,
        IAuthService authService,
        ILogger<SessionAuthMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static string? ExtractSessionToken(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Request.Cookies.TryGetValue(SessionCookieName, out var cookieToken) &&
            !string.IsNullOrWhiteSpace(cookieToken))
        {
            return cookieToken.Trim();
        }

        if (context.Request.Headers.TryGetValue(SessionHeaderName, out var headerValues))
        {
            for (var i = 0; i < headerValues.Count; i++)
            {
                var candidate = headerValues[i];
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    return candidate.Trim();
                }
            }
        }

        return null;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "no-store";
        }
        if (IsPublicPath(path) || !path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var token = ExtractSessionToken(context);
        if (_authService.ValidateSession(token, out _))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        HostLogMessages.UnauthorizedApiRequest(
            _logger,
            ClientIpHelper.GetClientIp(context),
            context.Request.Method,
            path.Value ?? "/");

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(
            new ApiErrorResponse("未授权或会话已过期，请先完成访问密钥验证。"),
            HostJsonContext.Default.ApiErrorResponse,
            contentType: null,
            cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static bool IsPublicPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value) || value == "/")
        {
            return true;
        }

        return PublicPaths.Contains(value);
    }
}

using System.Globalization;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/auth/status", GetStatusAsync);
        endpoints.MapPost("/api/auth/init", InitKeyAsync);
        endpoints.MapPost("/api/auth/login", LoginAsync);
        endpoints.MapPost("/api/auth/logout", LogoutAsync);
        endpoints.MapPut("/api/auth/key", ChangeKeyAsync);

        return endpoints;
    }

    private static async Task<IResult> GetStatusAsync(
        HttpContext httpContext,
        IAuthService authService,
        CancellationToken ct)
    {
        var token = SessionAuthMiddleware.ExtractSessionToken(httpContext);
        var status = await authService.GetStatusAsync(token, ct).ConfigureAwait(false);
        return Results.Json(
            status,
            HostJsonContext.Default.AuthStatusResult,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> InitKeyAsync(
        HttpContext httpContext,
        IAuthService authService,
        CancellationToken ct)
    {
        var (ok, request, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.AuthKeyRequest, ct)
            .ConfigureAwait(false);
        if (!ok || request is null)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "请求体无效。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var result = await authService
            .InitializeKeyAsync(request.AccessKey ?? string.Empty, clientIp, ct)
            .ConfigureAwait(false);

        return result.Outcome switch
        {
            AuthLoginOutcome.Success => CreateAuthenticatedResult(httpContext, result),
            AuthLoginOutcome.AlreadyInitialized => EndpointHelpers.Error(
                StatusCodes.Status409Conflict,
                result.ErrorMessage ?? "系统访问密钥已完成初始化。"),
            AuthLoginOutcome.InvalidFormat => EndpointHelpers.Error(
                StatusCodes.Status400BadRequest,
                result.ErrorMessage ?? "访问密钥格式无效。"),
            _ => EndpointHelpers.Error(
                StatusCodes.Status400BadRequest,
                result.ErrorMessage ?? "初始化访问密钥失败。")
        };
    }

    private static async Task<IResult> LoginAsync(
        HttpContext httpContext,
        IAuthService authService,
        CancellationToken ct)
    {
        var (ok, request, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.AuthKeyRequest, ct)
            .ConfigureAwait(false);
        if (!ok || request is null)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "请求体无效。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var result = await authService
            .LoginAsync(request.AccessKey ?? string.Empty, clientIp, ct)
            .ConfigureAwait(false);

        switch (result.Outcome)
        {
            case AuthLoginOutcome.Success:
                return CreateAuthenticatedResult(httpContext, result);

            case AuthLoginOutcome.InvalidKey:
                return EndpointHelpers.Error(
                    StatusCodes.Status401Unauthorized,
                    result.ErrorMessage ?? "访问密钥不正确。");

            case AuthLoginOutcome.Locked:
                var retryAfter = Math.Max(1, result.RetryAfterSeconds);
                httpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
                return EndpointHelpers.Error(
                    StatusCodes.Status429TooManyRequests,
                    result.ErrorMessage ?? "尝试次数过多，已临时锁定。",
                    retryAfter);

            case AuthLoginOutcome.NotInitialized:
                return EndpointHelpers.Error(
                    StatusCodes.Status409Conflict,
                    result.ErrorMessage ?? "系统尚未初始化访问密钥。");

            default:
                return EndpointHelpers.Error(
                    StatusCodes.Status400BadRequest,
                    result.ErrorMessage ?? "访问密钥校验失败。");
        }
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext httpContext,
        IAuthService authService,
        CancellationToken ct)
    {
        var token = SessionAuthMiddleware.ExtractSessionToken(httpContext);
        var clientIp = ClientIpHelper.GetClientIp(httpContext);

        await authService.LogoutAsync(token, clientIp, ct).ConfigureAwait(false);

        httpContext.Response.Cookies.Delete(
            SessionAuthMiddleware.SessionCookieName,
            BuildCookieOptions(httpContext, expiresAt: null));

        return EndpointHelpers.Ok();
    }

    private static async Task<IResult> ChangeKeyAsync(
        HttpContext httpContext,
        IAuthService authService,
        CancellationToken ct)
    {
        var (ok, request, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.ChangeKeyRequest, ct)
            .ConfigureAwait(false);
        if (!ok || request is null)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "请求体无效。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var result = await authService
            .ChangeKeyAsync(request.CurrentKey ?? string.Empty, request.NewKey ?? string.Empty, clientIp, ct)
            .ConfigureAwait(false);

        return result.Outcome switch
        {
            AuthChangeKeyOutcome.Success => EndpointHelpers.Ok(),
            AuthChangeKeyOutcome.InvalidCurrentKey => EndpointHelpers.Error(
                StatusCodes.Status401Unauthorized,
                result.ErrorMessage ?? "当前访问密钥不正确。"),
            AuthChangeKeyOutcome.InvalidNewKey => EndpointHelpers.Error(
                StatusCodes.Status400BadRequest,
                result.ErrorMessage ?? "新访问密钥格式无效。"),
            AuthChangeKeyOutcome.NotInitialized => EndpointHelpers.Error(
                StatusCodes.Status409Conflict,
                result.ErrorMessage ?? "系统尚未初始化访问密钥。"),
            _ => EndpointHelpers.Error(
                StatusCodes.Status400BadRequest,
                result.ErrorMessage ?? "修改访问密钥失败。")
        };
    }

    private static IResult CreateAuthenticatedResult(HttpContext httpContext, AuthLoginResult result)
    {
        if (!string.IsNullOrEmpty(result.SessionToken))
        {
            httpContext.Response.Cookies.Append(
                SessionAuthMiddleware.SessionCookieName,
                result.SessionToken,
                BuildCookieOptions(httpContext, result.ExpiresAt));
        }

        return Results.Json(
            new AuthLoginResponse(true, result.ExpiresAt),
            HostJsonContext.Default.AuthLoginResponse,
            statusCode: StatusCodes.Status200OK);
    }

    private static CookieOptions BuildCookieOptions(HttpContext httpContext, DateTimeOffset? expiresAt) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
        Secure = httpContext.Request.IsHttps,
        Expires = expiresAt
    };
}

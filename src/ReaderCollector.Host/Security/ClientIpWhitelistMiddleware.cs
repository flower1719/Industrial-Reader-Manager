using Microsoft.Extensions.Options;
using ReaderCollector.Application.Options;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Security;

public sealed class ClientIpWhitelistMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ClientIpWhitelistMiddleware> _logger;
    private readonly bool _enforceWhitelist;
    private readonly CidrNetwork[] _allowedNetworks;

    public ClientIpWhitelistMiddleware(
        RequestDelegate next,
        IOptions<CollectorOptions> options,
        ILogger<ClientIpWhitelistMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var rawCidrs = options?.Value.AllowedClientCidrs;
        if (rawCidrs is null || rawCidrs.Length == 0)
        {
            _enforceWhitelist = false;
            _allowedNetworks = Array.Empty<CidrNetwork>();
            return;
        }

        var parsed = new List<CidrNetwork>(rawCidrs.Length);
        var hasAnyNonEmpty = false;
        for (var i = 0; i < rawCidrs.Length; i++)
        {
            var entry = rawCidrs[i];
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            hasAnyNonEmpty = true;
            if (CidrNetwork.TryParse(entry, out var network) && network is not null)
            {
                parsed.Add(network);
            }
            else
            {
                HostLogMessages.InvalidCidrIgnored(_logger, entry);
            }
        }

        _enforceWhitelist = hasAnyNonEmpty;
        _allowedNetworks = parsed.Count > 0 ? parsed.ToArray() : Array.Empty<CidrNetwork>();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_enforceWhitelist)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var remoteIp = ClientIpHelper.GetNormalizedRemoteIp(context);
        if (remoteIp is not null)
        {
            for (var i = 0; i < _allowedNetworks.Length; i++)
            {
                if (_allowedNetworks[i].Contains(remoteIp))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }
            }
        }

        var clientIpText = ClientIpHelper.GetClientIp(context);
        HostLogMessages.ClientIpRejected(_logger, clientIpText, context.Request.Path.Value ?? "/");

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(
            new ApiErrorResponse("当前客户端 IP 不在允许访问的白名单网段内。"),
            HostJsonContext.Default.ApiErrorResponse,
            contentType: null,
            cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }
}

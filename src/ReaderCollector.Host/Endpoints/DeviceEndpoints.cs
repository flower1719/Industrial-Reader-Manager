using System.Text.Json;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Protocol;

namespace ReaderCollector.Host.Endpoints;

public static class DeviceEndpoints
{
    public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/devices", GetAllDevicesAsync);
        endpoints.MapGet("/api/devices/export", ExportDevicesAsync);
        endpoints.MapPost("/api/devices/import", ImportDevicesAsync);
        endpoints.MapPost("/api/devices/probe-batch", ProbeBatchAsync);

        endpoints.MapGet("/api/devices/{deviceId}", GetDeviceAsync);
        endpoints.MapPost("/api/devices", CreateDeviceAsync);
        endpoints.MapPut("/api/devices/{deviceId}", UpdateDeviceAsync);
        endpoints.MapDelete("/api/devices/{deviceId}", DeleteDeviceAsync);
        endpoints.MapPost("/api/devices/{deviceId}/enable", EnableDeviceAsync);
        endpoints.MapPost("/api/devices/{deviceId}/disable", DisableDeviceAsync);
        endpoints.MapPost("/api/devices/{deviceId}/reconnect", ReconnectDeviceAsync);
        endpoints.MapPost("/api/devices/{deviceId}/probe", ProbeDeviceAsync);

        return endpoints;
    }

    private static async Task<IResult> GetAllDevicesAsync(
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var query = httpContext.Request.Query;
        var networkZone = EndpointHelpers.GetOptionalString(query, "networkZone");
        var stateRaw = EndpointHelpers.GetOptionalString(query, "state");

        ReaderConnectionState? parsedState = null;
        if (stateRaw is not null)
        {
            if (!Enum.TryParse<ReaderConnectionState>(stateRaw, ignoreCase: true, out var stateVal) ||
                !Enum.IsDefined(stateVal))
            {
                return EndpointHelpers.Error(
                    StatusCodes.Status400BadRequest,
                    $"无效的设备状态筛选值：'{stateRaw}'。");
            }

            parsedState = stateVal;
        }

        var snapshots = await deviceService
            .GetAllSnapshotsAsync(networkZone, parsedState, ct)
            .ConfigureAwait(false);

        return Results.Json(
            snapshots,
            HostJsonContext.Default.IReadOnlyListDeviceSnapshot,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> GetDeviceAsync(
        string deviceId,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var snapshot = await deviceService.GetSnapshotAsync(deviceId, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            return EndpointHelpers.Error(
                StatusCodes.Status404NotFound,
                $"未找到设备 '{deviceId}'。");
        }

        return Results.Json(
            snapshot,
            HostJsonContext.Default.DeviceSnapshot,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> CreateDeviceAsync(
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var (ok, model, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.DeviceUpsertModel, ct)
            .ConfigureAwait(false);
        if (!ok || model is null)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "设备请求体无效。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        try
        {
            var snapshot = await deviceService
                .CreateDeviceAsync(model, clientIp, ct)
                .ConfigureAwait(false);

            httpContext.Response.Headers.Location = $"/api/devices/{Uri.EscapeDataString(snapshot.DeviceId)}";
            return Results.Json(
                snapshot,
                HostJsonContext.Default.DeviceSnapshot,
                statusCode: StatusCodes.Status201Created);
        }
        catch (DeviceValidationException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (DeviceConflictException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status409Conflict, ex.Message);
        }
    }

    private static async Task<IResult> UpdateDeviceAsync(
        string deviceId,
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var (ok, model, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.DeviceUpsertModel, ct)
            .ConfigureAwait(false);
        if (!ok || model is null)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "设备请求体无效。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        try
        {
            var snapshot = await deviceService
                .UpdateDeviceAsync(deviceId, model, clientIp, ct)
                .ConfigureAwait(false);

            return Results.Json(
                snapshot,
                HostJsonContext.Default.DeviceSnapshot,
                statusCode: StatusCodes.Status200OK);
        }
        catch (DeviceValidationException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (DeviceNotFoundException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status404NotFound, ex.Message);
        }
    }

    private static async Task<IResult> DeleteDeviceAsync(
        string deviceId,
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var deleted = await deviceService.DeleteDeviceAsync(deviceId, clientIp, ct).ConfigureAwait(false);
        if (!deleted)
        {
            return EndpointHelpers.Error(
                StatusCodes.Status404NotFound,
                $"未找到设备 '{deviceId}'。");
        }

        return EndpointHelpers.Ok();
    }

    private static async Task<IResult> EnableDeviceAsync(
        string deviceId,
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        try
        {
            var snapshot = await deviceService
                .SetEnabledAsync(deviceId, enabled: true, clientIp, ct)
                .ConfigureAwait(false);

            return Results.Json(
                snapshot,
                HostJsonContext.Default.DeviceSnapshot,
                statusCode: StatusCodes.Status200OK);
        }
        catch (DeviceNotFoundException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status404NotFound, ex.Message);
        }
    }

    private static async Task<IResult> DisableDeviceAsync(
        string deviceId,
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        try
        {
            var snapshot = await deviceService
                .SetEnabledAsync(deviceId, enabled: false, clientIp, ct)
                .ConfigureAwait(false);

            return Results.Json(
                snapshot,
                HostJsonContext.Default.DeviceSnapshot,
                statusCode: StatusCodes.Status200OK);
        }
        catch (DeviceNotFoundException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status404NotFound, ex.Message);
        }
    }

    private static async Task<IResult> ReconnectDeviceAsync(
        string deviceId,
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        try
        {
            var reconnected = await deviceService
                .ReconnectDeviceAsync(deviceId, clientIp, ct)
                .ConfigureAwait(false);

            return EndpointHelpers.Ok(reconnected);
        }
        catch (DeviceNotFoundException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status404NotFound, ex.Message);
        }
    }

    private static async Task<IResult> ProbeDeviceAsync(
        string deviceId,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        try
        {
            var result = await deviceService.ProbeDeviceAsync(deviceId, ct).ConfigureAwait(false);
            return Results.Json(
                result,
                HostJsonContext.Default.ReaderProbeResult,
                statusCode: StatusCodes.Status200OK);
        }
        catch (DeviceNotFoundException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status404NotFound, ex.Message);
        }
    }

    private static async Task<IResult> ProbeBatchAsync(
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var (ok, request, error) = await EndpointHelpers
            .TryReadOptionalJsonAsync(httpContext, HostJsonContext.Default.BatchProbeRequest, ct)
            .ConfigureAwait(false);
        if (!ok)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "批量探测请求体格式无效。");
        }

        var results = await deviceService
            .ProbeBatchAsync(request?.NetworkZone, request?.DeviceIds, ct)
            .ConfigureAwait(false);

        return Results.Json(
            results,
            HostJsonContext.Default.IReadOnlyListBatchProbeItem,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task ExportDevicesAsync(
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var configs = await deviceService.ExportDevicesAsync(ct).ConfigureAwait(false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            configs,
            HostIndentedJsonContext.Default.IReadOnlyListDeviceConfig);

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        httpContext.Response.Headers.ContentDisposition = "attachment; filename=\"devices-export.json\"";
        httpContext.Response.ContentLength = bytes.Length;
        await httpContext.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> ImportDevicesAsync(
        HttpContext httpContext,
        IDeviceManagementService deviceService,
        CancellationToken ct)
    {
        var (ok, request, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.ImportDevicesRequest, ct)
            .ConfigureAwait(false);
        if (!ok || request is null || request.Devices is null)
        {
            return EndpointHelpers.Error(
                StatusCodes.Status400BadRequest,
                error ?? "导入请求体无效，必须包含 devices 设备数组。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var result = await deviceService
            .ImportDevicesAsync(request.Devices, request.OverwriteExisting, clientIp, ct)
            .ConfigureAwait(false);

        return Results.Json(
            result,
            HostJsonContext.Default.DeviceImportResult,
            statusCode: StatusCodes.Status200OK);
    }
}

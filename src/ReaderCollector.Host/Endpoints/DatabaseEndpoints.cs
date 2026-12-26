using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Endpoints;

public static class DatabaseEndpoints
{
    public static IEndpointRouteBuilder MapDatabaseEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/database/config", GetConfig);
        endpoints.MapPut("/api/database/config", UpdateConfigAsync);
        endpoints.MapPost("/api/database/test", TestDraftConnectionAsync);
        endpoints.MapPost("/api/database/replay-fallback", ReplayFallbackAsync);

        return endpoints;
    }

    private static IResult GetConfig(IRuntimeDatabaseConfigService configService)
    {
        var view = configService.GetCurrentView();
        return Results.Json(
            view,
            HostJsonContext.Default.DatabaseConfigView,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> UpdateConfigAsync(
        HttpContext httpContext,
        IRuntimeDatabaseConfigService configService,
        CancellationToken ct)
    {
        var (ok, model, error) = await EndpointHelpers
            .TryReadRequiredJsonAsync(httpContext, HostJsonContext.Default.DatabaseConfigUpdateModel, ct)
            .ConfigureAwait(false);
        if (!ok || model is null)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "数据库配置请求体无效。");
        }

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        try
        {
            var updated = await configService
                .UpdateAsync(model, clientIp, ct)
                .ConfigureAwait(false);

            return Results.Json(
                updated,
                HostJsonContext.Default.DatabaseConfigView,
                statusCode: StatusCodes.Status200OK);
        }
        catch (DatabaseValidationException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    private static async Task<IResult> TestDraftConnectionAsync(
        HttpContext httpContext,
        IRuntimeDatabaseConfigService configService,
        IExternalTraceSink externalSink,
        ISqlServerFallbackCompensationService sqlServerComp,
        ILogQueryService logQueryService,
        CancellationToken ct)
    {
        var (ok, model, error) = await EndpointHelpers
            .TryReadOptionalJsonAsync(httpContext, HostJsonContext.Default.DatabaseConfigUpdateModel, ct)
            .ConfigureAwait(false);
        if (!ok)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, error ?? "测试请求体 JSON 格式无效。");
        }

        RuntimeDatabaseConfig draft;
        try
        {
            draft = configService.BuildDraftForTest(model);
        }
        catch (DatabaseValidationException ex)
        {
            return EndpointHelpers.Error(StatusCodes.Status400BadRequest, ex.Message);
        }

        var (healthy, message) = await externalSink.TestConnectionAsync(draft, ct).ConfigureAwait(false);
        var pending = await sqlServerComp.GetPendingCountAsync(ct).ConfigureAwait(false);

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var bulkMode = string.IsNullOrWhiteSpace(draft.SqlServerBulkWriteMode)
            ? "SqlBulkCopy"
            : draft.SqlServerBulkWriteMode;
        var auditLevel = !draft.SqlServerEnabled || healthy ? EventLogLevels.Info : EventLogLevels.Warn;

        // Strictly avoid logging credentials or raw connection strings.
        await logQueryService.RecordAuditAsync(
            $"操作员({clientIp})测试数据库配置连通性（启用：{draft.SqlServerEnabled}，结果：{(healthy ? "正常" : "异常")}，表：{draft.SqlServerTableName}，写入模式：{bulkMode}，兜底积压：{pending}）：{message}",
            auditLevel,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        var response = new SqlServerTestResponse(
            Enabled: draft.SqlServerEnabled,
            Healthy: healthy,
            Message: message,
            PendingFallbackCount: pending,
            TableName: draft.SqlServerTableName,
            BulkWriteMode: bulkMode,
            BatchSize: draft.SqlServerBatchSize,
            BatchFlushIntervalMs: draft.SqlServerBatchFlushIntervalMs);

        return Results.Json(
            response,
            HostJsonContext.Default.SqlServerTestResponse,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> ReplayFallbackAsync(
        HttpContext httpContext,
        IFallbackCompensationService sqliteComp,
        ISqlServerFallbackCompensationService sqlServerComp,
        ILogQueryService logQueryService,
        CancellationToken ct)
    {
        var sqliteReplayed = await sqliteComp.RunOnceAsync(ct).ConfigureAwait(false);
        var sqlServerReplayed = await sqlServerComp.RunOnceAsync(ct).ConfigureAwait(false);
        var sqliteRemaining = await sqliteComp.GetPendingCountAsync(ct).ConfigureAwait(false);
        var sqlServerRemaining = await sqlServerComp.GetPendingCountAsync(ct).ConfigureAwait(false);

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var auditLevel = sqliteRemaining > 0 || sqlServerRemaining > 0
            ? EventLogLevels.Warn
            : EventLogLevels.Info;

        await logQueryService.RecordAuditAsync(
            $"操作员({clientIp})手动触发断库兜底补传：SQLite 补传 {sqliteReplayed} 条（剩余 {sqliteRemaining} 条），SQL Server 补传 {sqlServerReplayed} 条（剩余 {sqlServerRemaining} 条）。",
            auditLevel,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        var result = new FallbackReplayResult(
            SqliteReplayed: sqliteReplayed,
            SqliteRemaining: sqliteRemaining,
            SqlServerReplayed: sqlServerReplayed,
            SqlServerRemaining: sqlServerRemaining);

        return Results.Json(
            result,
            HostJsonContext.Default.FallbackReplayResult,
            statusCode: StatusCodes.Status200OK);
    }
}

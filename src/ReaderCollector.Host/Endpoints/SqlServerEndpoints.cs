using ReaderCollector.Application.Models;
using ReaderCollector.Application.Ports;
using ReaderCollector.Application.Services;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;

namespace ReaderCollector.Host.Endpoints;

public static class SqlServerEndpoints
{
    public static IEndpointRouteBuilder MapSqlServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost("/api/sqlserver/test-connection", TestConnectionAsync);

        return endpoints;
    }

    private static async Task<IResult> TestConnectionAsync(
        HttpContext httpContext,
        IExternalTraceSink sqlServerSink,
        ISqlServerFallbackCompensationService fallbackService,
        IRuntimeDatabaseConfigService configService,
        ILogQueryService logQueryService,
        CancellationToken ct)
    {
        var current = configService.Current;
        var enabled = sqlServerSink.IsEnabled;
        var (healthy, message) = await sqlServerSink.CheckHealthAsync(ct).ConfigureAwait(false);
        var pendingFallbackCount = await fallbackService.GetPendingCountAsync(ct).ConfigureAwait(false);

        var bulkMode = string.IsNullOrWhiteSpace(current.SqlServerBulkWriteMode)
            ? "SqlBulkCopy"
            : current.SqlServerBulkWriteMode;

        var clientIp = ClientIpHelper.GetClientIp(httpContext);
        var auditLevel = !enabled || healthy ? EventLogLevels.Info : EventLogLevels.Warn;
        await logQueryService.RecordAuditAsync(
            $"操作员({clientIp})测试 SQL Server 连通性（启用：{enabled}，结果：{(healthy ? "正常" : "异常")}，表：{current.SqlServerTableName}，兜底积压：{pendingFallbackCount}）：{message}",
            auditLevel,
            "SYSTEM",
            EventLogCategories.Audit,
            ct).ConfigureAwait(false);

        var response = new SqlServerTestResponse(
            Enabled: enabled,
            Healthy: healthy,
            Message: message,
            PendingFallbackCount: pendingFallbackCount,
            TableName: current.SqlServerTableName ?? string.Empty,
            BulkWriteMode: bulkMode,
            BatchSize: current.SqlServerBatchSize,
            BatchFlushIntervalMs: current.SqlServerBatchFlushIntervalMs);

        return Results.Json(
            response,
            HostJsonContext.Default.SqlServerTestResponse,
            statusCode: StatusCodes.Status200OK);
    }
}

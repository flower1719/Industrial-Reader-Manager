using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;
using ReaderCollector.Application;
using ReaderCollector.Application.Options;
using ReaderCollector.Host.Endpoints;
using ReaderCollector.Host.Security;
using ReaderCollector.Host.Serialization;
using ReaderCollector.Infrastructure;
using ReaderCollector.Protocol;

namespace ReaderCollector.Host;

public static class ReaderCollectorApp
{
    public static WebApplication Build(
        string[] args,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        var webAppOptions = new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = WindowsServiceHelpers.IsWindowsService()
                ? AppContext.BaseDirectory
                : null
        };

        var builder = WebApplication.CreateSlimBuilder(webAppOptions);

        builder.Services.AddWindowsService(static options =>
        {
            options.ServiceName = "ReaderCollector";
        });

        builder.Services.ConfigureHttpJsonOptions(static options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, HostJsonContext.Default);
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        });

        builder.Services.Configure<CollectorOptions>(
            builder.Configuration.GetSection(CollectorOptions.SectionName));

        builder.Services.Configure<SqlServerSinkOptions>(
            builder.Configuration.GetSection(SqlServerSinkOptions.SectionName));

        // Exact lifecycle & dependency registration order:
        // 1. Protocol (static factory & built-in Generic.TcpClient)
        // 2. Infrastructure (SQLite WAL ADO.NET, RollingDeviceLogWriter starts first / stops last)
        // 3. Application (DB bootstrap -> Pipeline -> DeviceSessionManager -> Fallback -> Retention)
        builder.Services.AddReaderCollectorProtocol();
        builder.Services.AddReaderCollectorInfrastructure();
        builder.Services.AddReaderCollectorApplication();

        configureBuilder?.Invoke(builder);

        var app = builder.Build();

        app.UseMiddleware<ClientIpWhitelistMiddleware>();
        app.UseMiddleware<SessionAuthMiddleware>();

        app.MapStaticUiEndpoints();
        app.MapHealthEndpoints();
        app.MapSqlServerEndpoints();
        app.MapDatabaseEndpoints();
        app.MapAuthEndpoints();
        app.MapDeviceEndpoints();
        app.MapNetworkEndpoints();
        app.MapLogEndpoints();

        return app;
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ReaderCollector.Application.Services;

namespace ReaderCollector.Application;

public static class ApplicationServiceCollectionExtensions
{
    public static IServiceCollection AddReaderCollectorApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Dynamic runtime database config, sliding-window deduplicator & shared runtime registry
        services.TryAddSingleton<IRuntimeDatabaseConfigService, RuntimeDatabaseConfigService>();
        services.TryAddSingleton<IBarcodeDeduplicator, SlidingWindowBarcodeDeduplicator>();
        services.TryAddSingleton<DeviceRuntimeRegistry>();

        // Core application services
        services.TryAddSingleton<IRealtimeLogBroadcaster, RealtimeLogBroadcaster>();
        services.TryAddSingleton<ILogQueryService, LogQueryService>();
        services.TryAddSingleton<IAuthService, AuthService>();

        services.TryAddSingleton<SqlServerBatchDispatcher>();
        services.TryAddSingleton<ISqlServerBatchDispatcher>(static sp => sp.GetRequiredService<SqlServerBatchDispatcher>());

        services.TryAddSingleton<BarcodeIngestionPipeline>();
        services.TryAddSingleton<IBarcodeIngestionPipeline>(static sp => sp.GetRequiredService<BarcodeIngestionPipeline>());

        services.TryAddSingleton<DeviceSessionManager>();
        services.TryAddSingleton<IDeviceManagementService>(static sp => sp.GetRequiredService<DeviceSessionManager>());

        services.TryAddSingleton<FallbackCompensationWorker>();
        services.TryAddSingleton<IFallbackCompensationService>(static sp => sp.GetRequiredService<FallbackCompensationWorker>());

        services.TryAddSingleton<SqlServerFallbackCompensationWorker>();
        services.TryAddSingleton<ISqlServerFallbackCompensationService>(static sp => sp.GetRequiredService<SqlServerFallbackCompensationWorker>());

        services.TryAddSingleton<ISystemHealthService, SystemHealthService>();

        // Hosted service registration order (ASP.NET Core starts in forward order, stops in reverse order):
        // (Preceded by RollingDeviceLogWriter from AddReaderCollectorInfrastructure: starts first, stops last)
        // 1. DatabaseBootstrapHostedService      -> initializes SQLite schema, config access key, optional SQL Server schema
        // 2. SqlServerBatchDispatcher            -> starts before ingestion pipeline, stops AFTER pipeline finishes enqueueing
        // 3. BarcodeIngestionPipeline            -> starts before sessions, drains after sessions disconnect
        // 4. DeviceSessionManager                -> starts enabled devices last, disconnects first on shutdown
        // 5. FallbackCompensationWorker          -> periodic idempotent replay of local SQLite fallback JSONL files
        // 6. SqlServerFallbackCompensationWorker -> periodic idempotent replay of local SQL Server fallback JSONL files
        // 7. RetentionMaintenanceWorker          -> hourly expired session & dedup cache cleanup + daily DB/log retention
        services.AddSingleton<IHostedService, DatabaseBootstrapHostedService>();
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<SqlServerBatchDispatcher>());
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<BarcodeIngestionPipeline>());
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<DeviceSessionManager>());
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<FallbackCompensationWorker>());
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<SqlServerFallbackCompensationWorker>());
        services.AddSingleton<IHostedService, RetentionMaintenanceWorker>();

        return services;
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ReaderCollector.Application.Ports;
using ReaderCollector.Infrastructure.FileSystem;
using ReaderCollector.Infrastructure.Network;
using ReaderCollector.Infrastructure.Persistence;
using ReaderCollector.Infrastructure.SqlServer;

namespace ReaderCollector.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddReaderCollectorInfrastructure(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // SQLite WAL pure ADO.NET persistence
        services.AddSingleton<IDbConnectionFactory, SqliteConnectionFactory>();
        services.AddSingleton<IDatabaseInitializer, SqliteDatabaseInitializer>();
        services.AddSingleton<IDatabaseHealthProbe, SqliteDatabaseHealthProbe>();
        services.AddSingleton<IDeviceRepository, SqliteDeviceRepository>();
        services.AddSingleton<IBarcodeRepository, SqliteBarcodeRepository>();
        services.AddSingleton<IEventLogRepository, SqliteEventLogRepository>();
        services.AddSingleton<ISystemSettingRepository, SqliteSystemSettingRepository>();
        services.AddSingleton<IDatabaseConfigStore, SqliteDatabaseConfigStore>();

        // External SQL Server bulk trace sink & dedicated fallback spool
        services.AddSingleton<IExternalTraceSink, SqlServerTraceSink>();
        services.AddSingleton<ISqlServerFallbackSpoolStore, SqlServerJsonlFallbackSpoolStore>();

        // Local file system IO & disk protection
        services.AddSingleton<IDiskSpaceMonitor, DiskSpaceMonitor>();
        services.AddSingleton<RollingDeviceLogWriter>();
        services.AddSingleton<IDeviceLogWriter>(static sp => sp.GetRequiredService<RollingDeviceLogWriter>());
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<RollingDeviceLogWriter>());
        services.AddSingleton<IDeviceLogFileStore, DeviceLogFileStore>();
        services.AddSingleton<IFallbackSpoolStore, JsonlFallbackSpoolStore>();
        services.AddSingleton<IConfigSnapshotStore, AtomicConfigSnapshotStore>();

        // Local network interface discovery
        services.AddSingleton<INetworkInterfaceProvider, SystemNetworkInterfaceProvider>();

        return services;
    }
}

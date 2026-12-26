using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Application.Services;

public sealed class DatabaseBootstrapHostedService : IHostedService
{
    private readonly IDatabaseInitializer _databaseInitializer;
    private readonly IAuthService _authService;
    private readonly ILogger<DatabaseBootstrapHostedService> _logger;
    private readonly IExternalTraceSink? _externalTraceSink;
    private readonly IRuntimeDatabaseConfigService? _databaseConfigService;

    public DatabaseBootstrapHostedService(
        IDatabaseInitializer databaseInitializer,
        IAuthService authService,
        ILogger<DatabaseBootstrapHostedService> logger,
        IExternalTraceSink? externalTraceSink = null,
        IRuntimeDatabaseConfigService? databaseConfigService = null)
    {
        _databaseInitializer = databaseInitializer ?? throw new ArgumentNullException(nameof(databaseInitializer));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _externalTraceSink = externalTraceSink;
        _databaseConfigService = databaseConfigService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ApplicationLogMessages.DatabaseBootstrapStarting(_logger);

        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);

        if (_databaseConfigService is not null)
        {
            await _databaseConfigService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        await _authService.EnsureInitializedFromConfigAsync(cancellationToken).ConfigureAwait(false);

        if (_externalTraceSink is { IsEnabled: true })
        {
            try
            {
                await _externalTraceSink.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
                ApplicationLogMessages.SqlServerSchemaEnsured(_logger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ApplicationLogMessages.SqlServerSchemaBootstrapFailed(_logger, ex);
            }
        }

        ApplicationLogMessages.DatabaseBootstrapCompleted(_logger);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

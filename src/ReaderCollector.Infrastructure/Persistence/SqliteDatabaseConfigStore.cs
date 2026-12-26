using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Infrastructure.Serialization;

namespace ReaderCollector.Infrastructure.Persistence;

public sealed class SqliteDatabaseConfigStore : IDatabaseConfigStore
{
    private const string SettingKey = "runtime.database_config";
    private const double BytesPerMb = 1024.0 * 1024.0;

    private readonly ISystemSettingRepository _settingRepository;
    private readonly IOptions<CollectorOptions> _collectorOptions;
    private readonly ILogger<SqliteDatabaseConfigStore> _logger;

    public SqliteDatabaseConfigStore(
        ISystemSettingRepository settingRepository,
        IOptions<CollectorOptions> collectorOptions,
        ILogger<SqliteDatabaseConfigStore> logger)
    {
        _settingRepository = settingRepository ?? throw new ArgumentNullException(nameof(settingRepository));
        _collectorOptions = collectorOptions ?? throw new ArgumentNullException(nameof(collectorOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RuntimeDatabaseConfig?> LoadAsync(CancellationToken ct = default)
    {
        var json = await _settingRepository.GetAsync(SettingKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, InfrastructureJsonContext.Default.RuntimeDatabaseConfig);
        }
        catch (JsonException ex)
        {
            InfrastructureLogMessages.RuntimeDatabaseConfigDeserializeFailed(_logger, ex);
            return null;
        }
    }

    public async Task SaveAsync(RuntimeDatabaseConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        var json = JsonSerializer.Serialize(config, InfrastructureJsonContext.Default.RuntimeDatabaseConfig);
        await _settingRepository.SetAsync(SettingKey, json, ct).ConfigureAwait(false);
    }

    public (string Path, double SizeMb) GetSqliteFileInfo()
    {
        var fullPath = _collectorOptions.Value.GetDatabaseFilePath();
        long totalBytes = 0;

        totalBytes += TryGetFileLength(fullPath);
        totalBytes += TryGetFileLength(fullPath + "-wal");
        totalBytes += TryGetFileLength(fullPath + "-shm");

        return (fullPath, Math.Round(totalBytes / BytesPerMb, 2));
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0L;
        }
        catch (IOException)
        {
            return 0L;
        }
        catch (UnauthorizedAccessException)
        {
            return 0L;
        }
    }
}

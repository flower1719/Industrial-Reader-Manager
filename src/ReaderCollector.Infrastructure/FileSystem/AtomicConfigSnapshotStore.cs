using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;
using ReaderCollector.Infrastructure.Serialization;

namespace ReaderCollector.Infrastructure.FileSystem;

public sealed class AtomicConfigSnapshotStore : IConfigSnapshotStore, IDisposable
{
    private const string BackupFileName = "devices.backup.json";

    private readonly IOptions<CollectorOptions> _options;
    private readonly ILogger<AtomicConfigSnapshotStore> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public AtomicConfigSnapshotStore(
        IOptions<CollectorOptions> options,
        ILogger<AtomicConfigSnapshotStore> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task SaveDevicesSnapshotAsync(IReadOnlyList<DeviceConfig> devices, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(devices);

        var list = devices as List<DeviceConfig> ?? new List<DeviceConfig>(devices);
        var payload = JsonSerializer.SerializeToUtf8Bytes(list, InfrastructureIndentedJsonContext.Default.ListDeviceConfig);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var configDir = _options.Value.GetConfigDirectoryPath();
            Directory.CreateDirectory(configDir);

            var targetPath = Path.Combine(configDir, BackupFileName);
            var tempPath = Path.Combine(configDir, $"{BackupFileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 16384,
                    useAsync: false))
                {
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, targetPath, overwrite: true);
                InfrastructureLogMessages.ConfigSnapshotSaved(_logger, list.Count, targetPath);
            }
            catch
            {
                TryDeleteQuietly(tempPath);
                throw;
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public void Dispose()
    {
        _syncLock.Dispose();
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}

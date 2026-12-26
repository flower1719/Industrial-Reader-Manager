using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReaderCollector.Application.Options;
using ReaderCollector.Application.Ports;

namespace ReaderCollector.Infrastructure.FileSystem;

public sealed class DiskSpaceMonitor : IDiskSpaceMonitor
{
    private const double BytesPerMb = 1024.0 * 1024.0;

    private readonly IOptions<CollectorOptions> _options;
    private readonly ILogger<DiskSpaceMonitor> _logger;

    public DiskSpaceMonitor(
        IOptions<CollectorOptions> options,
        ILogger<DiskSpaceMonitor> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public DiskSpaceStatus CheckDiskSpace()
    {
        var opts = _options.Value;
        var targetPath = opts.GetLogsDirectoryPath();
        var rootPath = Path.GetPathRoot(targetPath);
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            rootPath = Path.GetPathRoot(opts.GetEffectiveBaseDirectory()) ?? AppContext.BaseDirectory;
        }

        try
        {
            var drive = new DriveInfo(rootPath);
            var freeMb = Math.Round(drive.AvailableFreeSpace / BytesPerMb, 2);
            var totalMb = Math.Round(drive.TotalSize / BytesPerMb, 2);
            var minFreeMb = Math.Max(0, opts.MinFreeDiskMb);
            var isLow = freeMb < minFreeMb;

            return new DiskSpaceStatus(freeMb, totalMb, isLow, drive.Name);
        }
        catch (Exception ex)
        {
            InfrastructureLogMessages.DiskSpaceCheckFailed(_logger, targetPath, ex);
            return new DiskSpaceStatus(0, 0, false, rootPath);
        }
    }
}

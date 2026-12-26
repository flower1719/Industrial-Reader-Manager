namespace ReaderCollector.Application.Ports;

public sealed record DiskSpaceStatus(
    double FreeMb,
    double TotalMb,
    bool IsLow,
    string RootPath);

public interface IDiskSpaceMonitor
{
    DiskSpaceStatus CheckDiskSpace();
}

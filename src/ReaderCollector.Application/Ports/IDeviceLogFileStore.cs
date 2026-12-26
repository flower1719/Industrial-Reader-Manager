using ReaderCollector.Application.Models;

namespace ReaderCollector.Application.Ports;

public sealed class InvalidLogPathException : Exception
{
    public InvalidLogPathException(string message) : base(message)
    {
    }
}

public interface IDeviceLogFileStore
{
    Task<IReadOnlyList<LogFileEntry>> ListFilesAsync(string? deviceId, CancellationToken ct = default);
    string ResolveSafeFilePath(string date, string fileName);
}

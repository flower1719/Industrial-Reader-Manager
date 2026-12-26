namespace ReaderCollector.Application.Models;

public sealed record LogFileEntry(
    string Date,
    string FileName,
    string DeviceId,
    long SizeBytes,
    DateTimeOffset LastModifiedAt);

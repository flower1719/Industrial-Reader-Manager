using System.Text.Json.Serialization;
using ReaderCollector.Application.Models;

namespace ReaderCollector.Host.Contracts;

public sealed record ApiErrorResponse(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? RetryAfterSeconds = null);

public sealed record ApiOkResponse(bool Ok = true);

public sealed record AuthKeyRequest(string AccessKey);

public sealed record AuthLoginResponse(bool Authenticated, DateTimeOffset? ExpiresAt);

public sealed record ChangeKeyRequest(string CurrentKey, string NewKey);

public sealed record BatchProbeRequest(string? NetworkZone = null, List<string>? DeviceIds = null);

public sealed record ImportDevicesRequest(List<DeviceUpsertModel> Devices, bool OverwriteExisting = false);

public sealed record SqlServerTestResponse(
    bool Enabled,
    bool Healthy,
    string Message,
    long PendingFallbackCount,
    string TableName,
    string BulkWriteMode,
    int BatchSize,
    int BatchFlushIntervalMs);

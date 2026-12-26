using System.Text.Json.Serialization;
using ReaderCollector.Application.Models;
using ReaderCollector.Host.Contracts;
using ReaderCollector.Protocol;

namespace ReaderCollector.Host.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ApiErrorResponse))]
[JsonSerializable(typeof(ApiOkResponse))]
[JsonSerializable(typeof(AuthKeyRequest))]
[JsonSerializable(typeof(AuthLoginResponse))]
[JsonSerializable(typeof(ChangeKeyRequest))]
[JsonSerializable(typeof(AuthStatusResult))]
[JsonSerializable(typeof(DeviceSnapshot))]
[JsonSerializable(typeof(IReadOnlyList<DeviceSnapshot>))]
[JsonSerializable(typeof(List<DeviceSnapshot>))]
[JsonSerializable(typeof(DeviceConfig))]
[JsonSerializable(typeof(IReadOnlyList<DeviceConfig>))]
[JsonSerializable(typeof(List<DeviceConfig>))]
[JsonSerializable(typeof(DeviceUpsertModel))]
[JsonSerializable(typeof(List<DeviceUpsertModel>))]
[JsonSerializable(typeof(ImportDevicesRequest))]
[JsonSerializable(typeof(DeviceImportResult))]
[JsonSerializable(typeof(BatchProbeRequest))]
[JsonSerializable(typeof(BatchProbeItem))]
[JsonSerializable(typeof(IReadOnlyList<BatchProbeItem>))]
[JsonSerializable(typeof(List<BatchProbeItem>))]
[JsonSerializable(typeof(BatchProbeItem[]))]
[JsonSerializable(typeof(ReaderProbeResult))]
[JsonSerializable(typeof(NetworkInterfaceInfo))]
[JsonSerializable(typeof(IReadOnlyList<NetworkInterfaceInfo>))]
[JsonSerializable(typeof(List<NetworkInterfaceInfo>))]
[JsonSerializable(typeof(IReadOnlyCollection<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(RealtimeLogEvent))]
[JsonSerializable(typeof(BarcodeRecord))]
[JsonSerializable(typeof(PagedResult<BarcodeRecord>))]
[JsonSerializable(typeof(DeviceEventRecord))]
[JsonSerializable(typeof(PagedResult<DeviceEventRecord>))]
[JsonSerializable(typeof(LogFileEntry))]
[JsonSerializable(typeof(IReadOnlyList<LogFileEntry>))]
[JsonSerializable(typeof(List<LogFileEntry>))]
[JsonSerializable(typeof(SystemHealthSnapshot))]
[JsonSerializable(typeof(SqlServerTestResponse))]
[JsonSerializable(typeof(DatabaseConfigView))]
[JsonSerializable(typeof(DatabaseConfigUpdateModel))]
[JsonSerializable(typeof(FallbackReplayResult))]
[JsonSerializable(typeof(ReaderConnectionState))]
[JsonSerializable(typeof(ReaderProbeStatus))]
public partial class HostJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(DeviceConfig))]
[JsonSerializable(typeof(IReadOnlyList<DeviceConfig>))]
[JsonSerializable(typeof(List<DeviceConfig>))]
public partial class HostIndentedJsonContext : JsonSerializerContext
{
}

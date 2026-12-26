using System.Text.Json.Serialization;
using ReaderCollector.Application.Models;

namespace ReaderCollector.Infrastructure.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(BarcodeRecord))]
[JsonSerializable(typeof(PanelTraceRecord))]
[JsonSerializable(typeof(RuntimeDatabaseConfig))]
[JsonSerializable(typeof(List<DeviceConfig>))]
public partial class InfrastructureJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(List<DeviceConfig>))]
public partial class InfrastructureIndentedJsonContext : JsonSerializerContext
{
}

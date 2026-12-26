using ReaderCollector.Protocol;

namespace ReaderCollector.Application.Models;

public static class RealtimeLogKinds
{
    public const string Barcode = "BARCODE";
    public const string State = "STATE";
    public const string Event = "EVENT";
}

public sealed record RealtimeLogEvent
{
    public string Kind { get; init; } = RealtimeLogKinds.Event;
    public string DeviceId { get; init; } = string.Empty;
    public string NetworkZone { get; init; } = string.Empty;
    public string Level { get; init; } = EventLogLevels.Info;
    public string Category { get; init; } = EventLogCategories.System;
    public string Message { get; init; } = string.Empty;
    public string? Barcode { get; init; }
    public string? RawPayload { get; init; }
    public string? RawHex { get; init; }
    public bool? IsNoRead { get; init; }
    public ReaderConnectionState? State { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DeviceConnectionTimes? ConnectionTimes { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
}

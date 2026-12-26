namespace ReaderCollector.Application.Models;

public sealed record PanelTraceRecord
{
    public string Id { get; init; } = string.Empty;
    public string MainEqpId { get; init; } = string.Empty;
    public string MainEqpName { get; init; } = string.Empty;
    public string SubEqpId { get; init; } = string.Empty;
    public string SubEqpName { get; init; } = string.Empty;
    public DateTimeOffset DateTime { get; init; }
    public string LotId { get; init; } = string.Empty;
    public string PanelId { get; init; } = string.Empty;
    public string SliceType { get; init; } = string.Empty;
    public string TraceType { get; init; } = "TrackIn";
    public int EffectiveDedupWindowSeconds { get; init; }
}

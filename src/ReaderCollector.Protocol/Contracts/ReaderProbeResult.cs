namespace ReaderCollector.Protocol;

public sealed record ReaderProbeResult(
    ReaderProbeStatus Status,
    long LatencyMs,
    string ResolvedEndpoint,
    string DiagnosticMessage);

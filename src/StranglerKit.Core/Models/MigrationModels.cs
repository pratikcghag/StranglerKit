namespace StranglerKit.Core.Models;

public enum TrafficTarget
{
    Legacy = 0,
    Modern = 1
}

public enum ParityVerdict
{
    ExactMatch = 0,
    SemanticDrift = 1,
    ModernFault = 2
}

public sealed record FieldDiff(
    string JsonPath,
    string? LegacyValue,
    string? ModernValue,
    string Reason);

public sealed record DiffResult(
    bool IsMatch,
    IReadOnlyList<FieldDiff> Differences);

public sealed record ShadowComparisonRecord(
    Guid Id,
    DateTime TimestampUtc,
    string Route,
    string JobId,
    TrafficTarget ServedBy,
    ParityVerdict Verdict,
    long LegacyLatencyMs,
    long ModernLatencyMs,
    IReadOnlyList<FieldDiff> Differences,
    string LegacyPayloadJson,
    string ModernPayloadJson);

public sealed record RollbackEvent(
    DateTime TimestampUtc,
    int PreviousCanaryPercent,
    double ObservedParityPercent,
    string Reason);

public sealed record MigrationPolicy
{
    public int CanaryWeightPercent { get; init; } = 10;
    public double MinParityThresholdPercent { get; init; } = 95.0;
    public int MinSamplesBeforeRollback { get; init; } = 10;

    /// <summary>How many of the latest comparisons count towards parity.</summary>
    public int ParityWindowSize { get; init; } = 100;
    public bool AutoRollbackEnabled { get; init; } = true;
    public decimal NumericTolerance { get; init; } = 0.00m;
    public IReadOnlySet<string> IgnoredFields { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "generatedAtUtc",
        "traceId",
        "serverNode"
    };
}

public sealed record MigrationSnapshot(
    int CanaryWeightPercent,
    bool AutoRollbackEnabled,
    double MinParityThresholdPercent,
    bool CircuitTripped,
    int TotalRequests,
    int ExactMatches,
    int SemanticDrifts,
    int ModernFaults,
    double ParityPercent,
    double AvgLegacyLatencyMs,
    double AvgModernLatencyMs,
    int ShadowQueueDropped,
    bool DriftBugInjected,
    IReadOnlyList<ShadowComparisonRecord> RecentComparisons,
    IReadOnlyList<RollbackEvent> RollbackHistory);

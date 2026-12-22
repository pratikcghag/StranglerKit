using System.Collections.Concurrent;
using StranglerKit.Core.Diff;
using StranglerKit.Core.Models;
using StranglerKit.Core.Simulation;

namespace StranglerKit.Core.Proxy;

public sealed record ProxyExecutionResult(
    TrafficTarget ServedBy,
    int StatusCode,
    string ResponseJson,
    long LatencyMs,
    ShadowComparisonRecord Comparison);

/// <summary>
/// Strangler-Fig &amp; Shadow-Traffic coordinator.
/// - Routes traffic between Legacy and Modern according to CanaryWeightPercent
/// - Performs semantic JSON diffing with configurable tolerances &amp; ignored fields
/// - Rolls the canary back to 0% when parity over the most recent comparisons drops below the threshold
/// </summary>
public sealed class ShadowTrafficCoordinator
{
    private readonly IErpBackendPair _backends;
    private readonly SemanticJsonDiffEngine _diffEngine;
    private readonly ConcurrentQueue<ShadowComparisonRecord> _recent = new();
    private readonly ConcurrentQueue<RollbackEvent> _rollbacks = new();
    private readonly Queue<bool> _window = new();
    private readonly object _lock = new();

    private MigrationPolicy _policy = new();
    private bool _driftBugInjected;
    private bool _circuitTripped;
    private int _requestSeq;
    private int _totalRequests;
    private int _latencySamples;
    private int _exactMatches;
    private int _semanticDrifts;
    private int _modernFaults;
    private int _shadowQueueDropped;
    private long _totalLegacyLatencyMs;
    private long _totalModernLatencyMs;

    public ShadowTrafficCoordinator(IErpBackendPair backends, SemanticJsonDiffEngine diffEngine)
    {
        _backends = backends;
        _diffEngine = diffEngine;
    }

    public MigrationPolicy CurrentPolicy
    {
        get { lock (_lock) return _policy; }
    }

    public void SetCanaryWeight(int percent)
    {
        lock (_lock)
        {
            _policy = _policy with { CanaryWeightPercent = Math.Clamp(percent, 0, 100) };
            if (percent > 0)
            {
                // Judge the new canary on its own traffic, not on what caused the last rollback.
                _circuitTripped = false;
                _window.Clear();
            }
        }
    }

    public void Configure(MigrationPolicy policy)
    {
        lock (_lock) _policy = policy;
    }

    public void SetAutoRollback(bool enabled, double minParityPercent = 95.0)
    {
        lock (_lock)
        {
            _policy = _policy with
            {
                AutoRollbackEnabled = enabled,
                MinParityThresholdPercent = Math.Clamp(minParityPercent, 50.0, 100.0)
            };
        }
    }

    public void SetDriftBugInjected(bool injected)
    {
        lock (_lock) _driftBugInjected = injected;
    }

    /// <summary>Picks the backend for the next request, spreading the canary share evenly.</summary>
    public TrafficTarget NextTarget()
    {
        lock (_lock)
        {
            var weight = _policy.CanaryWeightPercent;
            return (long)_requestSeq++ * weight % 100 < weight ? TrafficTarget.Modern : TrafficTarget.Legacy;
        }
    }

    public void RecordDroppedComparison()
    {
        lock (_lock) _shadowQueueDropped++;
    }

    /// <summary>Records a finished comparison. Response bodies are not kept, only the fields that differ.</summary>
    public void RecordComparison(string route, TrafficTarget servedBy, IReadOnlyList<FieldDiff> differences, long legacyMs, long modernMs) =>
        RecordOutcome(NewRecord(route, servedBy, differences.Count == 0 ? ParityVerdict.ExactMatch : ParityVerdict.SemanticDrift, legacyMs, modernMs, differences));

    /// <param name="statusCode">The 5xx status, or 0 when Modern did not answer.</param>
    public void RecordModernFault(string route, int statusCode, long modernMs) =>
        RecordOutcome(NewRecord(route, TrafficTarget.Legacy, ParityVerdict.ModernFault, 0, modernMs,
            [new FieldDiff("$status", null, statusCode == 0 ? "no answer" : statusCode.ToString(), "Modern service failed")]));

    private static ShadowComparisonRecord NewRecord(
        string route, TrafficTarget servedBy, ParityVerdict verdict, long legacyMs, long modernMs, IReadOnlyList<FieldDiff> differences) =>
        new(Guid.NewGuid(), DateTime.UtcNow, route, string.Empty, servedBy, verdict, legacyMs, modernMs, differences, string.Empty, string.Empty);

    public async Task<ProxyExecutionResult> ExecuteAsync(string route, string jobId, CancellationToken ct = default)
    {
        MigrationPolicy policy;
        bool injectBug;
        lock (_lock)
        {
            policy = _policy;
            injectBug = _driftBugInjected;
        }

        var servedBy = NextTarget();

        var legacyTask = _backends.CallLegacyAsync(route, jobId, ct);
        var modernTask = _backends.CallModernAsync(route, jobId, injectBug, ct);
        await Task.WhenAll(legacyTask, modernTask);

        var legacy = legacyTask.Result;
        var modern = modernTask.Result;

        ParityVerdict verdict;
        IReadOnlyList<FieldDiff> diffs;

        if (modern.StatusCode >= 500)
        {
            verdict = ParityVerdict.ModernFault;
            diffs = [new FieldDiff("$", $"HTTP {legacy.StatusCode}", $"HTTP {modern.StatusCode}", "Modern service returned 5xx error")];
        }
        else
        {
            var diffResult = _diffEngine.Compare(legacy.JsonBody, modern.JsonBody, policy);
            verdict = diffResult.IsMatch ? ParityVerdict.ExactMatch : ParityVerdict.SemanticDrift;
            diffs = diffResult.Differences;
        }

        var record = new ShadowComparisonRecord(
            Id: Guid.NewGuid(),
            TimestampUtc: DateTime.UtcNow,
            Route: route,
            JobId: jobId,
            ServedBy: servedBy,
            Verdict: verdict,
            LegacyLatencyMs: legacy.LatencyMs,
            ModernLatencyMs: modern.LatencyMs,
            Differences: diffs,
            LegacyPayloadJson: legacy.JsonBody,
            ModernPayloadJson: modern.JsonBody);

        RecordOutcome(record);

        var activeResponse = servedBy == TrafficTarget.Modern && modern.StatusCode < 500 ? modern : legacy;
        return new ProxyExecutionResult(servedBy, activeResponse.StatusCode, activeResponse.JsonBody, activeResponse.LatencyMs, record);
    }

    public async Task<MigrationSnapshot> RunTrafficBurstAsync(int count = 40, CancellationToken ct = default)
    {
        string[] routes = ["/erp/jobs/{id}/costing", "/erp/bom/{id}/quote", "/erp/wip/{id}/margin"];
        for (var i = 0; i < count; i++)
        {
            var jobNum = 4000 + _totalRequests + 1;
            var route = routes[i % routes.Length];
            await ExecuteAsync(route, $"JOB-{jobNum}", ct);
        }

        return GetSnapshot();
    }

    public void Reset()
    {
        lock (_lock)
        {
            _totalRequests = 0;
            _latencySamples = 0;
            _exactMatches = 0;
            _semanticDrifts = 0;
            _modernFaults = 0;
            _totalLegacyLatencyMs = 0;
            _totalModernLatencyMs = 0;
            _shadowQueueDropped = 0;
            _circuitTripped = false;
            _driftBugInjected = false;
            _requestSeq = 0;
            _window.Clear();
            _policy = new MigrationPolicy();
            while (_recent.TryDequeue(out _)) { }
            while (_rollbacks.TryDequeue(out _)) { }
        }
    }

    public MigrationSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            var parity = Math.Round(WindowParity(), 1);

            var avgLegacy = _latencySamples == 0 ? 0.0 : Math.Round((double)_totalLegacyLatencyMs / _latencySamples, 1);
            var avgModern = _latencySamples == 0 ? 0.0 : Math.Round((double)_totalModernLatencyMs / _latencySamples, 1);

            return new MigrationSnapshot(
                CanaryWeightPercent: _policy.CanaryWeightPercent,
                AutoRollbackEnabled: _policy.AutoRollbackEnabled,
                MinParityThresholdPercent: _policy.MinParityThresholdPercent,
                CircuitTripped: _circuitTripped,
                TotalRequests: _totalRequests,
                ExactMatches: _exactMatches,
                SemanticDrifts: _semanticDrifts,
                ModernFaults: _modernFaults,
                ParityPercent: parity,
                AvgLegacyLatencyMs: avgLegacy,
                AvgModernLatencyMs: avgModern,
                ShadowQueueDropped: _shadowQueueDropped,
                DriftBugInjected: _driftBugInjected,
                RecentComparisons: _recent.Reverse().Take(20).ToList(),
                RollbackHistory: _rollbacks.Reverse().Take(10).ToList());
        }
    }

    private double WindowParity() =>
        _window.Count == 0 ? 100.0 : (double)_window.Count(matched => matched) / _window.Count * 100.0;

    private void RecordOutcome(ShadowComparisonRecord record)
    {
        lock (_lock)
        {
            _totalRequests++;
            if (record.Verdict != ParityVerdict.ModernFault)
            {
                // A failed call has no comparable pair of timings.
                _latencySamples++;
                _totalLegacyLatencyMs += record.LegacyLatencyMs;
                _totalModernLatencyMs += record.ModernLatencyMs;
            }

            switch (record.Verdict)
            {
                case ParityVerdict.ExactMatch: _exactMatches++; break;
                case ParityVerdict.SemanticDrift: _semanticDrifts++; break;
                case ParityVerdict.ModernFault: _modernFaults++; break;
            }

            _window.Enqueue(record.Verdict == ParityVerdict.ExactMatch);
            while (_window.Count > _policy.ParityWindowSize)
                _window.Dequeue();

            _recent.Enqueue(record);
            while (_recent.Count > 50)
                _recent.TryDequeue(out _);

            if (_policy.AutoRollbackEnabled
                && _policy.CanaryWeightPercent > 0
                && _window.Count >= _policy.MinSamplesBeforeRollback)
            {
                var parity = WindowParity();
                if (parity < _policy.MinParityThresholdPercent)
                {
                    var prevWeight = _policy.CanaryWeightPercent;
                    _policy = _policy with { CanaryWeightPercent = 0 };
                    _circuitTripped = true;
                    _rollbacks.Enqueue(new RollbackEvent(
                        DateTime.UtcNow,
                        prevWeight,
                        Math.Round(parity, 1),
                        $"Parity dropped to {parity:0.0}% (below {_policy.MinParityThresholdPercent:0.0}% threshold). Snapped canary {prevWeight}% -> 0% Legacy."));
                }
            }
        }
    }
}

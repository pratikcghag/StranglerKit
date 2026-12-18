using System.Collections.Concurrent;
using System.Threading.Channels;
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
/// - Protects production with an automatic Circuit-Breaker Rollback if parity drops below threshold
/// </summary>
public sealed class ShadowTrafficCoordinator
{
    private readonly IErpBackendPair _backends;
    private readonly SemanticJsonDiffEngine _diffEngine;
    private readonly ConcurrentQueue<ShadowComparisonRecord> _recent = new();
    private readonly ConcurrentQueue<RollbackEvent> _rollbacks = new();
    private readonly Channel<Func<Task>> _shadowQueue;
    private readonly object _lock = new();

    private MigrationPolicy _policy = new();
    private bool _driftBugInjected;
    private bool _circuitTripped;
    private int _requestSeq;
    private int _totalRequests;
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
        _shadowQueue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropWrite
        });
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
                _circuitTripped = false;
            }
        }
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

    public bool TryEnqueueShadowWork(Func<Task> work)
    {
        if (_shadowQueue.Writer.TryWrite(work))
            return true;

        Interlocked.Increment(ref _shadowQueueDropped);
        return false;
    }

    public async Task<ProxyExecutionResult> ExecuteAsync(string route, string jobId, CancellationToken ct = default)
    {
        MigrationPolicy policy;
        bool injectBug;
        lock (_lock)
        {
            policy = _policy;
            injectBug = _driftBugInjected;
        }

        var seq = Interlocked.Increment(ref _requestSeq);
        var routeToModern = policy.CanaryWeightPercent > 0 && ((seq - 1) % 100) < policy.CanaryWeightPercent;
        var servedBy = routeToModern ? TrafficTarget.Modern : TrafficTarget.Legacy;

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
            _exactMatches = 0;
            _semanticDrifts = 0;
            _modernFaults = 0;
            _totalLegacyLatencyMs = 0;
            _totalModernLatencyMs = 0;
            _shadowQueueDropped = 0;
            _circuitTripped = false;
            _driftBugInjected = false;
            _policy = new MigrationPolicy();
            while (_recent.TryDequeue(out _)) { }
            while (_rollbacks.TryDequeue(out _)) { }
        }
    }

    public MigrationSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            var parity = _totalRequests == 0
                ? 100.0
                : Math.Round((double)_exactMatches / _totalRequests * 100.0, 1);

            var avgLegacy = _totalRequests == 0 ? 0.0 : Math.Round((double)_totalLegacyLatencyMs / _totalRequests, 1);
            var avgModern = _totalRequests == 0 ? 0.0 : Math.Round((double)_totalModernLatencyMs / _totalRequests, 1);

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

    private void RecordOutcome(ShadowComparisonRecord record)
    {
        lock (_lock)
        {
            _totalRequests++;
            _totalLegacyLatencyMs += record.LegacyLatencyMs;
            _totalModernLatencyMs += record.ModernLatencyMs;

            switch (record.Verdict)
            {
                case ParityVerdict.ExactMatch: _exactMatches++; break;
                case ParityVerdict.SemanticDrift: _semanticDrifts++; break;
                case ParityVerdict.ModernFault: _modernFaults++; break;
            }

            _recent.Enqueue(record);
            while (_recent.Count > 50)
                _recent.TryDequeue(out _);

            if (_policy.AutoRollbackEnabled
                && _policy.CanaryWeightPercent > 0
                && _totalRequests >= _policy.MinSamplesBeforeRollback)
            {
                var parity = (double)_exactMatches / _totalRequests * 100.0;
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

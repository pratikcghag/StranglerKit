using StranglerKit.Core.Diff;
using StranglerKit.Core.Models;
using StranglerKit.Core.Proxy;
using StranglerKit.Core.Simulation;

namespace StranglerKit.Tests;

public sealed class ShadowTrafficCoordinatorTests
{
    [Fact]
    public async Task RunTrafficBurst_HealthyModernService_Maintains100PercentParityAndCanaryWeight()
    {
        var coordinator = new ShadowTrafficCoordinator(new SimulatedErpBackendPair(), new SemanticJsonDiffEngine());
        coordinator.SetCanaryWeight(50);

        var snapshot = await coordinator.RunTrafficBurstAsync(30);

        Assert.Equal(30, snapshot.TotalRequests);
        Assert.Equal(100.0, snapshot.ParityPercent);
        Assert.Equal(50, snapshot.CanaryWeightPercent);
        Assert.False(snapshot.CircuitTripped);
        Assert.Empty(snapshot.RollbackHistory);
    }

    [Fact]
    public async Task RunTrafficBurst_InjectedRoundingBug_TripsCircuitBreakerAndRollsBackToZero()
    {
        var coordinator = new ShadowTrafficCoordinator(new SimulatedErpBackendPair(), new SemanticJsonDiffEngine());
        coordinator.SetCanaryWeight(50);
        coordinator.SetDriftBugInjected(true);

        var snapshot = await coordinator.RunTrafficBurstAsync(30);

        Assert.True(snapshot.SemanticDrifts > 0);
        Assert.True(snapshot.ParityPercent < 95.0);
        Assert.True(snapshot.CircuitTripped);
        Assert.Equal(0, snapshot.CanaryWeightPercent);
        Assert.NotEmpty(snapshot.RollbackHistory);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCanaryIsZero_AlwaysServesLegacyResponse()
    {
        var coordinator = new ShadowTrafficCoordinator(new SimulatedErpBackendPair(), new SemanticJsonDiffEngine());
        coordinator.SetCanaryWeight(0);

        var result = await coordinator.ExecuteAsync("/erp/jobs/{id}/costing", "JOB-9001");

        Assert.Equal(TrafficTarget.Legacy, result.ServedBy);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(ParityVerdict.ExactMatch, result.Comparison.Verdict);
    }
}

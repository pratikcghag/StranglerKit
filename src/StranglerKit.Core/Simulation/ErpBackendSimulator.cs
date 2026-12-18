using System.Text.Json;

namespace StranglerKit.Core.Simulation;

public sealed record BackendResponse(int StatusCode, string JsonBody, long LatencyMs);

public interface IErpBackendPair
{
    Task<BackendResponse> CallLegacyAsync(string route, string jobId, CancellationToken ct = default);
    Task<BackendResponse> CallModernAsync(string route, string jobId, bool injectDriftBug, CancellationToken ct = default);
}

/// <summary>
/// Simulates a Legacy ETO Manufacturing ERP service vs. a Modern .NET 9 replacement
/// for job-costing, BOM quoting, and margin calculation endpoints.
/// </summary>
public sealed class SimulatedErpBackendPair : IErpBackendPair
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public Task<BackendResponse> CallLegacyAsync(string route, string jobId, CancellationToken ct = default)
    {
        var hash = Math.Abs(StringComparer.Ordinal.GetHashCode(jobId));
        var materialCost = decimal.Round(4200m + (hash % 18500) + 0.45m, 2);
        var laborHours = 24 + (hash % 160);
        var laborCost = decimal.Round(laborHours * 87.50m, 2);
        var overhead = decimal.Round((materialCost + laborCost) * 0.14m, 2, MidpointRounding.AwayFromZero);
        var totalCost = decimal.Round(materialCost + laborCost + overhead, 2);
        var latency = 48 + (hash % 55); // Legacy monolith: slower (~50-105ms)

        var payload = new
        {
            jobId,
            route,
            currency = "USD",
            serverNode = "legacy-erp-win2016-01",
            generatedAtUtc = DateTime.UtcNow,
            traceId = Guid.NewGuid().ToString("N")[..12],
            breakdown = new
            {
                materialCost,
                laborHours,
                laborCost,
                overheadRate = 0.14m,
                overheadAmount = overhead
            },
            totals = new
            {
                totalCost,
                targetMarginPercent = 22.50m,
                quotedPrice = decimal.Round(totalCost * 1.225m, 2, MidpointRounding.AwayFromZero)
            }
        };

        return Task.FromResult(new BackendResponse(200, JsonSerializer.Serialize(payload, JsonOpts), latency));
    }

    public Task<BackendResponse> CallModernAsync(string route, string jobId, bool injectDriftBug, CancellationToken ct = default)
    {
        var hash = Math.Abs(StringComparer.Ordinal.GetHashCode(jobId));
        var materialCost = decimal.Round(4200m + (hash % 18500) + 0.45m, 2);
        var laborHours = 24 + (hash % 160);
        var laborCost = decimal.Round(laborHours * 87.50m, 2);

        // When drift bug is injected, simulate a classic enterprise migration bug:
        // banker's rounding / wrong overhead rate (13.5% instead of 14%) on 35% of jobs.
        var shouldDrift = injectDriftBug && (hash % 3 == 0);
        var overheadRate = shouldDrift ? 0.135m : 0.14m;
        var overhead = decimal.Round((materialCost + laborCost) * overheadRate, 2, MidpointRounding.AwayFromZero);
        var totalCost = decimal.Round(materialCost + laborCost + overhead, 2);
        var latency = 7 + (hash % 14); // Modern .NET 9 service: fast (~7-21ms)

        var payload = new
        {
            jobId,
            route,
            currency = "USD",
            serverNode = "modern-dotnet9-aks-04",
            generatedAtUtc = DateTime.UtcNow.AddMilliseconds(3),
            traceId = Guid.NewGuid().ToString("N")[..12],
            breakdown = new
            {
                materialCost,
                laborHours,
                laborCost,
                overheadRate,
                overheadAmount = overhead
            },
            totals = new
            {
                totalCost,
                targetMarginPercent = 22.50m,
                quotedPrice = decimal.Round(totalCost * 1.225m, 2, MidpointRounding.AwayFromZero)
            }
        };

        return Task.FromResult(new BackendResponse(200, JsonSerializer.Serialize(payload, JsonOpts), latency));
    }
}

using StranglerKit.Core.Diff;
using StranglerKit.Core.Models;

namespace StranglerKit.Tests;

public sealed class SemanticJsonDiffEngineTests
{
    private readonly SemanticJsonDiffEngine _engine = new();

    [Fact]
    public void Compare_IgnoresConfiguredVolatileFieldsAndMatches()
    {
        const string legacy = """{"jobId":"JOB-1","traceId":"aaa","generatedAtUtc":"2026-01-01T00:00:00Z","totals":{"totalCost":1000.00}}""";
        const string modern = """{"jobId":"JOB-1","traceId":"zzz","generatedAtUtc":"2026-01-01T00:00:05Z","totals":{"totalCost":1000.00}}""";

        var result = _engine.Compare(legacy, modern);

        Assert.True(result.IsMatch);
        Assert.Empty(result.Differences);
    }

    [Fact]
    public void Compare_DetectsNestedNumericDriftWithExactJsonPath()
    {
        const string legacy = """{"jobId":"JOB-2","totals":{"overheadAmount":140.00,"totalCost":1140.00}}""";
        const string modern = """{"jobId":"JOB-2","totals":{"overheadAmount":135.00,"totalCost":1135.00}}""";

        var result = _engine.Compare(legacy, modern);

        Assert.False(result.IsMatch);
        Assert.Equal(2, result.Differences.Count);
        Assert.Contains(result.Differences, d => d.JsonPath == "$.totals.overheadAmount");
        Assert.Contains(result.Differences, d => d.JsonPath == "$.totals.totalCost");
    }

    [Fact]
    public void Compare_RespectsNumericToleranceWhenConfigured()
    {
        const string legacy = """{"quotedPrice":1250.00}""";
        const string modern = """{"quotedPrice":1250.01}""";

        var strict = _engine.Compare(legacy, modern, new MigrationPolicy { NumericTolerance = 0.00m });
        var tolerant = _engine.Compare(legacy, modern, new MigrationPolicy { NumericTolerance = 0.01m });

        Assert.False(strict.IsMatch);
        Assert.True(tolerant.IsMatch);
    }

    [Fact]
    public void Compare_DetectsMissingFieldsInModernPayload()
    {
        const string legacy = """{"jobId":"JOB-3","currency":"USD"}""";
        const string modern = """{"jobId":"JOB-3"}""";

        var result = _engine.Compare(legacy, modern);

        Assert.False(result.IsMatch);
        var diff = Assert.Single(result.Differences);
        Assert.Equal("$.currency", diff.JsonPath);
        Assert.Null(diff.ModernValue);
    }

    [Fact]
    public void Compare_KeepsLongValuesOutOfTheResult()
    {
        var result = new SemanticJsonDiffEngine().Compare($$"""{"a":"{{new string('x', 5000)}}"}""", "not json");

        Assert.False(result.IsMatch);
        Assert.All(result.Differences, d => Assert.True(d.LegacyValue!.Length < 250));
    }

    [Fact]
    public void Compare_ShowsSmallNumericDifferences()
    {
        var diff = Assert.Single(new SemanticJsonDiffEngine().Compare("""{"rate":1.00001}""", """{"rate":1.00002}""").Differences);

        Assert.Equal(("1.00001", "1.00002"), (diff.LegacyValue, diff.ModernValue));
    }
}

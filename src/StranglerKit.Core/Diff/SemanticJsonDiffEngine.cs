using System.Text.Json;
using StranglerKit.Core.Models;

namespace StranglerKit.Core.Diff;

/// <summary>
/// Deep recursive JSON semantic diff engine for Legacy vs. Modern parity verification.
/// Supports ignored volatile fields (e.g. timestamps, trace IDs) and configurable decimal tolerances.
/// </summary>
public sealed class SemanticJsonDiffEngine
{
    private const int MaxValueLength = 200;

    public DiffResult Compare(string legacyJson, string modernJson, MigrationPolicy? policy = null)
    {
        policy ??= new MigrationPolicy();
        var diffs = new List<FieldDiff>();

        try
        {
            using var legacyDoc = JsonDocument.Parse(legacyJson);
            using var modernDoc = JsonDocument.Parse(modernJson);

            CompareElement("$", legacyDoc.RootElement, modernDoc.RootElement, policy, diffs);
        }
        catch (JsonException ex)
        {
            diffs.Add(new FieldDiff("$", legacyJson, modernJson, $"Invalid JSON payload: {ex.Message}"));
        }

        return new DiffResult(diffs.Count == 0, diffs.ConvertAll(Shorten));
    }

    /// <summary>Keeps whole payloads out of memory and off the dashboard.</summary>
    private static FieldDiff Shorten(FieldDiff diff) =>
        diff with { LegacyValue = Shorten(diff.LegacyValue), ModernValue = Shorten(diff.ModernValue) };

    private static string? Shorten(string? value) =>
        value is { Length: > MaxValueLength } ? value[..MaxValueLength] + "..." : value;

    private static void CompareElement(
        string path,
        JsonElement legacy,
        JsonElement modern,
        MigrationPolicy policy,
        List<FieldDiff> diffs)
    {
        if (legacy.ValueKind != modern.ValueKind)
        {
            diffs.Add(new FieldDiff(path, legacy.ToString(), modern.ToString(), $"Type mismatch ({legacy.ValueKind} vs {modern.ValueKind})"));
            return;
        }

        switch (legacy.ValueKind)
        {
            case JsonValueKind.Object:
                CompareObject(path, legacy, modern, policy, diffs);
                break;

            case JsonValueKind.Array:
                CompareArray(path, legacy, modern, policy, diffs);
                break;

            case JsonValueKind.Number:
                CompareNumber(path, legacy, modern, policy.NumericTolerance, diffs);
                break;

            case JsonValueKind.String:
                if (!string.Equals(legacy.GetString(), modern.GetString(), StringComparison.Ordinal))
                {
                    diffs.Add(new FieldDiff(path, legacy.GetString(), modern.GetString(), "String value mismatch"));
                }
                break;

            case JsonValueKind.True:
            case JsonValueKind.False:
                if (legacy.GetBoolean() != modern.GetBoolean())
                {
                    diffs.Add(new FieldDiff(path, legacy.GetBoolean().ToString(), modern.GetBoolean().ToString(), "Boolean mismatch"));
                }
                break;
        }
    }

    private static void CompareObject(
        string path,
        JsonElement legacy,
        JsonElement modern,
        MigrationPolicy policy,
        List<FieldDiff> diffs)
    {
        var legacyProps = ReadProperties(legacy);
        var modernProps = ReadProperties(modern);

        var allNames = new HashSet<string>(legacyProps.Keys, StringComparer.Ordinal);
        allNames.UnionWith(modernProps.Keys);

        foreach (var name in allNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (policy.IgnoredFields.Contains(name))
                continue;

            var childPath = $"{path}.{name}";
            var inLegacy = legacyProps.TryGetValue(name, out var lVal);
            var inModern = modernProps.TryGetValue(name, out var mVal);

            if (inLegacy && !inModern)
            {
                diffs.Add(new FieldDiff(childPath, lVal.ToString(), null, "Missing field in Modern response"));
            }
            else if (!inLegacy && inModern)
            {
                diffs.Add(new FieldDiff(childPath, null, mVal.ToString(), "Unexpected extra field in Modern response"));
            }
            else
            {
                CompareElement(childPath, lVal, mVal, policy, diffs);
            }
        }
    }

    /// <summary>When a name is repeated the last value wins, as in most JSON readers.</summary>
    private static Dictionary<string, JsonElement> ReadProperties(JsonElement element)
    {
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            properties[property.Name] = property.Value;
        return properties;
    }

    private static void CompareArray(
        string path,
        JsonElement legacy,
        JsonElement modern,
        MigrationPolicy policy,
        List<FieldDiff> diffs)
    {
        var lLen = legacy.GetArrayLength();
        var mLen = modern.GetArrayLength();

        if (lLen != mLen)
        {
            diffs.Add(new FieldDiff(path, $"[{lLen} items]", $"[{mLen} items]", "Array length mismatch"));
            return;
        }

        for (var i = 0; i < lLen; i++)
        {
            CompareElement($"{path}[{i}]", legacy[i], modern[i], policy, diffs);
        }
    }

    private static void CompareNumber(
        string path,
        JsonElement legacy,
        JsonElement modern,
        decimal tolerance,
        List<FieldDiff> diffs)
    {
        if (legacy.TryGetDecimal(out var lDec) && modern.TryGetDecimal(out var mDec))
        {
            if (Math.Abs(lDec - mDec) > tolerance)
            {
                diffs.Add(new FieldDiff(path, legacy.GetRawText(), modern.GetRawText(), $"Numeric drift of {mDec - lDec:+0.############;-0.############;0}"));
            }
            return;
        }

        if (!string.Equals(legacy.GetRawText(), modern.GetRawText(), StringComparison.Ordinal))
        {
            diffs.Add(new FieldDiff(path, legacy.GetRawText(), modern.GetRawText(), "Numeric value mismatch"));
        }
    }
}

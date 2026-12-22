using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using StranglerKit.Core.Diff;
using StranglerKit.Core.Models;
using StranglerKit.Core.Proxy;

namespace StranglerKit.Web.Proxy;

/// <summary>Holds finished requests until <see cref="ShadowWorker"/> compares them. Drops new ones when full.</summary>
public sealed class ShadowQueue(ProxyOptions options, ShadowTrafficCoordinator coordinator)
{
    private readonly Channel<ShadowJob> _jobs = Channel.CreateBounded<ShadowJob>(options.ShadowQueueSize);

    public void TryAdd(ShadowJob job)
    {
        if (!_jobs.Writer.TryWrite(job)) coordinator.RecordDroppedComparison();
    }

    public IAsyncEnumerable<ShadowJob> ReadAllAsync(CancellationToken ct) => _jobs.Reader.ReadAllAsync(ct);
}

/// <summary>Repeats each request on the other backend and compares the two answers.</summary>
public sealed class ShadowWorker(
    ShadowQueue queue,
    BackendClient backends,
    ShadowTrafficCoordinator coordinator,
    SemanticJsonDiffEngine diffEngine,
    ProxyOptions options,
    ILogger<ShadowWorker> logger) : BackgroundService
{
    private const int Workers = 4;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => RunAsync(stoppingToken)));

    private async Task RunAsync(CancellationToken ct)
    {
        await foreach (var job in queue.ReadAllAsync(ct))
        {
            try
            {
                await CompareAsync(job, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not compare {Path}", job.Request.Path);
            }
        }
    }

    private async Task CompareAsync(ShadowJob job, CancellationToken ct)
    {
        var other = job.ServedBy == TrafficTarget.Legacy ? TrafficTarget.Modern : TrafficTarget.Legacy;
        var timer = Stopwatch.StartNew();
        BackendResult shadow;

        // HttpClient's own timeout ends at the headers, so a body that never finishes would hold this worker.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            using var response = await backends.SendAsync(other, job.Request, body: null, isShadow: true, timeout.Token);
            var body = await ShadowProxy.CopyBodyAsync(response, Stream.Null, options.MaxComparedBytes, timeout.Token);
            shadow = new BackendResult((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, body, timer.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // A Legacy outage says nothing about Modern, so only a Modern failure counts against parity.
            if (other == TrafficTarget.Modern)
                coordinator.RecordModernFault(job.Request.Path, 0, timer.ElapsedMilliseconds);
            return;
        }

        var (legacy, modern) = other == TrafficTarget.Modern ? (job.Served, shadow) : (shadow, job.Served);
        if (other == TrafficTarget.Legacy && legacy.StatusCode >= 500) return;

        if (modern.StatusCode >= 500 && legacy.StatusCode < 500)
            coordinator.RecordModernFault(job.Request.Path, modern.StatusCode, modern.LatencyMs);
        else
            coordinator.RecordComparison(job.Request.Path, job.ServedBy, Diff(legacy, modern), legacy.LatencyMs, modern.LatencyMs);
    }

    private IReadOnlyList<FieldDiff> Diff(BackendResult legacy, BackendResult modern)
    {
        if (legacy.StatusCode != modern.StatusCode)
            return [new FieldDiff("$status", legacy.StatusCode.ToString(), modern.StatusCode.ToString(), "Status code mismatch")];

        if (legacy.Body is null || modern.Body is null)
            return [new FieldDiff("$", Size(legacy), Size(modern), "Only one response was small enough to compare")];

        if (IsJson(legacy) && IsJson(modern))
            return diffEngine.Compare(Encoding.UTF8.GetString(legacy.Body), Encoding.UTF8.GetString(modern.Body), coordinator.CurrentPolicy).Differences;

        return legacy.Body.AsSpan().SequenceEqual(modern.Body)
            ? []
            : [new FieldDiff("$", Size(legacy), Size(modern), "Response bodies differ")];
    }

    private static bool IsJson(BackendResult result) =>
        result.Body is { Length: > 0 } && result.ContentType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true;

    private static string Size(BackendResult result) => result.Body is null ? "too large" : $"{result.Body.Length} bytes";
}

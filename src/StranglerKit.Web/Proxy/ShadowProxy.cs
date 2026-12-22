using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using StranglerKit.Core.Models;
using StranglerKit.Core.Proxy;

namespace StranglerKit.Web.Proxy;

/// <summary>What one backend answered. Body is null when it was too large to compare.</summary>
public sealed record BackendResult(int StatusCode, string? ContentType, byte[]? Body, long LatencyMs);

public sealed record ShadowJob(CapturedRequest Request, TrafficTarget ServedBy, BackendResult Served);

/// <summary>
/// Forwards a request to one backend, streams the answer to the caller, then queues the same request
/// for the other backend. Only GET requests are shadowed or sent to Modern. Everything else goes to
/// Legacy once, because repeating a write would apply it twice.
/// </summary>
public sealed class ShadowProxy(
    BackendClient backends,
    ShadowTrafficCoordinator coordinator,
    ShadowQueue queue,
    ProxyOptions options,
    ILogger<ShadowProxy> logger)
{
    public async Task HandleAsync(HttpContext context, PathString path)
    {
        var request = BackendClient.Capture(context.Request, path);
        var hasBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;
        var isRead = HttpMethods.IsGet(request.Method) && !hasBody;
        var target = isRead ? coordinator.NextTarget() : TrafficTarget.Legacy;

        var timer = Stopwatch.StartNew();
        HttpResponseMessage? response = null;
        try
        {
            response = await TrySendAsync(target, request, hasBody ? context.Request.Body : null, context.RequestAborted);

            if (target == TrafficTarget.Modern && (response is null || (int)response.StatusCode >= 500))
            {
                // The caller should not pay for a Modern fault, and a GET is safe to repeat on Legacy.
                coordinator.RecordModernFault(path, (int?)response?.StatusCode ?? 0, timer.ElapsedMilliseconds);
                response?.Dispose();
                target = TrafficTarget.Legacy;
                isRead = false;
                timer.Restart();
                response = await TrySendAsync(target, request, null, context.RequestAborted);
            }

            if (response is null)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            BackendClient.CopyHeaders(response, context.Response);
            var body = await CopyBodyAsync(response, context.Response.Body, options.MaxComparedBytes, context.RequestAborted);

            if (isRead && body is not null)
            {
                var served = new BackendResult((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, body, timer.ElapsedMilliseconds);
                queue.TryAdd(new ShadowJob(request, target, served));
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller disconnected, so there is nobody left to answer.
        }
        catch (IOException) when (target == TrafficTarget.Modern && !context.RequestAborted.IsCancellationRequested)
        {
            // Part of the answer is already sent, so it cannot be retried. Count it and drop the connection.
            coordinator.RecordModernFault(path, 0, timer.ElapsedMilliseconds);
            context.Abort();
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<HttpResponseMessage?> TrySendAsync(TrafficTarget target, CapturedRequest request, Stream? body, CancellationToken ct)
    {
        try
        {
            return await backends.SendAsync(target, request, body, isShadow: false, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "{Target} did not answer {Method} {Path}", target, request.Method, request.Path);
            return null;
        }
    }

    /// <summary>Copies the body to the destination and returns it, or null when it is larger than the limit.</summary>
    internal static async Task<byte[]?> CopyBodyAsync(HttpResponseMessage response, Stream destination, int limit, CancellationToken ct)
    {
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        MemoryStream? copy = new();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            if (copy is null) continue;
            if (copy.Length + read > limit) copy = null;
            else copy.Write(buffer, 0, read);
        }
        return copy?.ToArray();
    }
}

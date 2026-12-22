using Microsoft.AspNetCore.Http.Extensions;
using StranglerKit.Core.Models;

namespace StranglerKit.Web.Proxy;

/// <summary>The parts of an incoming read request needed to repeat it after the caller has gone.</summary>
public sealed record CapturedRequest(
    string Method,
    PathString Path,
    QueryString Query,
    IReadOnlyList<KeyValuePair<string, string[]>> Headers);

public sealed class BackendClient(HttpClient http, ProxyOptions options)
{
    // Hop-by-hop headers describe one connection and must not be passed on (RFC 9110, section 7.6.1).
    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "Proxy-Connection",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host",

        // Without this header both backends reply uncompressed, so the bodies can be compared.
        "Accept-Encoding"
    };

    public static CapturedRequest Capture(HttpRequest request, PathString path) => new(
        request.Method,
        path,
        request.QueryString,
        request.Headers
            .Where(h => !NotForwarded.Contains(h.Key))
            .Select(h => KeyValuePair.Create(h.Key, h.Value.Select(v => v ?? string.Empty).ToArray()))
            .Append(KeyValuePair.Create("X-Forwarded-Host", new[] { request.Host.Value ?? string.Empty }))
            .Append(KeyValuePair.Create("X-Forwarded-Proto", new[] { request.Scheme }))
            .ToList());

    /// <summary>Sends the request and returns as soon as the response headers arrive.</summary>
    public Task<HttpResponseMessage> SendAsync(TrafficTarget target, CapturedRequest request, Stream? body, bool isShadow, CancellationToken ct)
    {
        var backend = target == TrafficTarget.Legacy ? options.LegacyUrl! : options.ModernUrl!;

        // BuildAbsolute keeps the configured host even for paths such as "//other-host/".
        var uri = UriHelper.BuildAbsolute(
            backend.Scheme,
            HostString.FromUriComponent(backend),
            PathString.FromUriComponent(backend.AbsolutePath.TrimEnd('/')),
            request.Path,
            request.Query);

        var message = new HttpRequestMessage(new HttpMethod(request.Method), uri);
        if (body is not null) message.Content = new StreamContent(body);

        foreach (var (name, values) in request.Headers)
        {
            if (!message.Headers.TryAddWithoutValidation(name, values))
                message.Content?.Headers.TryAddWithoutValidation(name, values);
        }

        if (isShadow) message.Headers.TryAddWithoutValidation("X-Shadow-Request", "true");
        return http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public static void CopyHeaders(HttpResponseMessage from, HttpResponse to)
    {
        foreach (var header in from.Headers.Concat(from.Content.Headers))
        {
            if (!NotForwarded.Contains(header.Key))
                to.Headers[header.Key] = header.Value.ToArray();
        }
    }
}

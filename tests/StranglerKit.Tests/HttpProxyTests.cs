using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StranglerKit.Core.Models;
using StranglerKit.Core.Proxy;

namespace StranglerKit.Tests;

/// <summary>Runs the proxy in front of two real HTTP servers.</summary>
public sealed class HttpProxyTests
{
    [Fact]
    public async Task Get_IsAnsweredByLegacy_AndComparedWithModern()
    {
        await using var setup = await Setup.StartAsync(Json("""{"total":10.5,"traceId":"a"}"""), Json("""{"total":10.5,"traceId":"b"}"""));

        var response = await setup.Client.GetAsync("/proxy/jobs/7?currency=INR");

        Assert.Equal("""{"total":10.5,"traceId":"a"}""", await response.Content.ReadAsStringAsync());
        var snapshot = await setup.WaitForAsync(s => s.TotalRequests == 1);
        Assert.Equal(1, snapshot.ExactMatches);
        Assert.Equal("GET /jobs/7?currency=INR", Assert.Single(setup.Legacy.Requests));
        Assert.Equal("GET /jobs/7?currency=INR shadow", Assert.Single(setup.Modern.Requests));
    }

    [Fact]
    public async Task Caller_DoesNotWaitForASlowModernService()
    {
        await using var setup = await Setup.StartAsync(Json("{}"), async context =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), context.RequestAborted);
            await context.Response.WriteAsJsonAsync(new { });
        });

        var timer = Stopwatch.StartNew();
        await setup.Client.GetStringAsync("/proxy/slow");

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"The caller waited {timer.Elapsed}.");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Writes_ReachLegacyOnce_AndNeverReachModern(string method)
    {
        await using var setup = await Setup.StartAsync(Echo, Echo, canaryPercent: 100);
        var request = new HttpRequestMessage(new HttpMethod(method), "/proxy/orders");
        if (method != "DELETE") request.Content = new StringContent("""{"qty":3}""", Encoding.UTF8, "application/json");

        var response = await setup.Client.SendAsync(request);

        Assert.Equal(method == "DELETE" ? "" : """{"qty":3}""", await response.Content.ReadAsStringAsync());
        await Task.Delay(300);
        Assert.Equal($"{method} /orders", Assert.Single(setup.Legacy.Requests));
        Assert.Empty(setup.Modern.Requests);
    }

    [Fact]
    public async Task ModernFailure_IsHiddenFromTheCaller_AndCounted()
    {
        await using var setup = await Setup.StartAsync(Json("""{"ok":true}"""), Status(500), canaryPercent: 100);

        var response = await setup.Client.GetAsync("/proxy/jobs/1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"ok":true}""", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, (await setup.WaitForAsync(s => s.TotalRequests == 1)).ModernFaults);
    }

    [Fact]
    public async Task ModernOffline_IsHiddenFromTheCaller()
    {
        await using var setup = await Setup.StartAsync(Json("""{"ok":true}"""), Json("{}"), canaryPercent: 100);
        await setup.Modern.DisposeAsync();

        var response = await setup.Client.GetAsync("/proxy/jobs/1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Drift_RollsTheCanaryBack_AndAFreshCanaryIsNotJudgedOnOldTraffic()
    {
        var modernTotal = "9.99";
        await using var setup = await Setup.StartAsync(Json("""{"total":10}"""), c => Json($$"""{"total":{{modernTotal}}}""")(c), canaryPercent: 50);

        for (var i = 0; i < 12; i++) await setup.Client.GetStringAsync($"/proxy/jobs/{i}");
        var rolledBack = await setup.WaitForAsync(s => s.TotalRequests == 12);
        Assert.True(rolledBack.CircuitTripped);
        Assert.Equal(0, rolledBack.CanaryWeightPercent);
        Assert.Contains(rolledBack.RecentComparisons, r => r.Differences.Any(d => d.JsonPath == "$.total"));

        modernTotal = "10";
        setup.Coordinator.SetCanaryWeight(25);
        for (var i = 0; i < 12; i++) await setup.Client.GetStringAsync($"/proxy/jobs/{i}");
        var healthy = await setup.WaitForAsync(s => s.TotalRequests == 24);
        Assert.False(healthy.CircuitTripped);
        Assert.Equal(25, healthy.CanaryWeightPercent);
        Assert.Equal(100, healthy.ParityPercent);
    }

    [Fact]
    public async Task HeadersStatusAndRedirects_PassThroughUnchanged()
    {
        await using var setup = await Setup.StartAsync(context =>
        {
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = "/login";
            context.Response.Headers["X-Auth-Seen"] = context.Request.Headers.Authorization.ToString();
            return Task.CompletedTask;
        }, Status(302));
        var request = new HttpRequestMessage(HttpMethod.Get, "/proxy/account");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer abc");

        var response = await setup.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/login", response.Headers.Location?.ToString());
        Assert.Equal("Bearer abc", response.Headers.GetValues("X-Auth-Seen").Single());
    }

    [Fact]
    public async Task PathThatLooksLikeAnotherHost_StaysOnTheConfiguredBackend()
    {
        await using var setup = await Setup.StartAsync(Json("{}"), Json("{}"));

        await setup.Client.GetAsync("/proxy//example.com/steal");

        Assert.Equal("GET //example.com/steal", Assert.Single(setup.Legacy.Requests));
    }

    [Fact]
    public async Task LargeResponse_ReachesTheCallerInFull_WithoutBeingCompared()
    {
        var big = new string('x', 3 * 1024 * 1024);
        await using var setup = await Setup.StartAsync(c => c.Response.WriteAsync(big), c => c.Response.WriteAsync(big));

        Assert.Equal(big.Length, (await setup.Client.GetStringAsync("/proxy/export")).Length);

        await Task.Delay(300);
        Assert.Empty(setup.Modern.Requests);
    }

    [Fact]
    public async Task RepeatedJsonKeys_AreStillCompared()
    {
        await using var setup = await Setup.StartAsync(Json("""{"a":1,"a":2}"""), Json("""{"a":1,"a":3}"""));

        await setup.Client.GetStringAsync("/proxy/jobs/1");

        Assert.Equal(1, (await setup.WaitForAsync(s => s.TotalRequests == 1)).SemanticDrifts);
    }

    [Fact]
    public async Task ModernThatBreaksOffMidResponse_CountsAsAFault()
    {
        await using var setup = await Setup.StartAsync(Json("{}"), async context =>
        {
            context.Response.ContentLength = 100;
            await context.Response.WriteAsync("{");
            await context.Response.Body.FlushAsync();
            await Task.Delay(200);
            context.Abort();
        });

        await setup.Client.GetStringAsync("/proxy/jobs/1");

        Assert.Equal(1, (await setup.WaitForAsync(s => s.TotalRequests == 1)).ModernFaults);
    }

    [Fact]
    public async Task CanaryAnswerThatBreaksOff_CountsAsAFault()
    {
        await using var setup = await Setup.StartAsync(Json("{}"), async context =>
        {
            context.Response.ContentLength = 100;
            await context.Response.WriteAsync("{");
            await context.Response.Body.FlushAsync();
            await Task.Delay(200);
            context.Abort();
        }, canaryPercent: 100);

        await Assert.ThrowsAnyAsync<Exception>(() => setup.Client.GetStringAsync("/proxy/jobs/1"));

        Assert.Equal(1, (await setup.WaitForAsync(s => s.TotalRequests == 1)).ModernFaults);
    }

    [Fact]
    public async Task ModernThatHangsMidResponse_DoesNotStopLaterComparisons()
    {
        await using var setup = await Setup.StartAsync(Json("{}"), async context =>
        {
            await Json("{}")(context);
            await context.Response.Body.FlushAsync();
            if (context.Request.Path.StartsWithSegments("/hang"))
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
        }, timeoutSeconds: 1);

        for (var i = 0; i < 4; i++) await setup.Client.GetStringAsync($"/proxy/hang/{i}");
        await setup.Client.GetStringAsync("/proxy/jobs/1");

        var snapshot = await setup.WaitForAsync(s => s.TotalRequests == 5);
        Assert.Equal(4, snapshot.ModernFaults);
        Assert.Equal(1, snapshot.ExactMatches);
    }

    [Fact]
    public async Task LegacyOffline_Returns502()
    {
        await using var setup = await Setup.StartAsync(Json("{}"), Json("{}"));
        await setup.Legacy.DisposeAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await setup.Client.GetAsync("/proxy/jobs/1")).StatusCode);
    }

    private static RequestDelegate Json(string body) => context =>
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(body);
    };

    private static RequestDelegate Status(int code) => context =>
    {
        context.Response.StatusCode = code;
        return Task.CompletedTask;
    };

    private static Task Echo(HttpContext context) => context.Request.Body.CopyToAsync(context.Response.Body);

    private sealed class Backend(WebApplication app, string url, ConcurrentQueue<string> requests) : IAsyncDisposable
    {
        public string Url => url;
        public ConcurrentQueue<string> Requests => requests;

        public static async Task<Backend> StartAsync(RequestDelegate handler)
        {
            var requests = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.Run(context =>
            {
                var shadow = context.Request.Headers.ContainsKey("X-Shadow-Request") ? " shadow" : "";
                requests.Enqueue($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}{shadow}");
                return handler(context);
            });
            await app.StartAsync();
            var url = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new Backend(app, url, requests);
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private sealed class Setup(Backend legacy, Backend modern, WebApplicationFactory<Program> factory) : IAsyncDisposable
    {
        public Backend Legacy => legacy;
        public Backend Modern => modern;
        public HttpClient Client { get; } = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        public ShadowTrafficCoordinator Coordinator => factory.Services.GetRequiredService<ShadowTrafficCoordinator>();

        public static async Task<Setup> StartAsync(RequestDelegate legacyHandler, RequestDelegate modernHandler, int canaryPercent = 0, int timeoutSeconds = 30)
        {
            var legacy = await Backend.StartAsync(legacyHandler);
            var modern = await Backend.StartAsync(modernHandler);
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
                .UseSetting("Proxy:LegacyUrl", legacy.Url)
                .UseSetting("Proxy:ModernUrl", modern.Url)
                .UseSetting("Proxy:CanaryPercent", canaryPercent.ToString())
                .UseSetting("Proxy:TimeoutSeconds", timeoutSeconds.ToString())
                .UseSetting("Proxy:IgnoredFields:0", "traceId"));
            return new Setup(legacy, modern, factory);
        }

        public async Task<MigrationSnapshot> WaitForAsync(Func<MigrationSnapshot, bool> condition)
        {
            for (var i = 0; i < 100; i++)
            {
                var snapshot = Coordinator.GetSnapshot();
                if (condition(snapshot)) return snapshot;
                await Task.Delay(50);
            }
            throw new TimeoutException($"Gave up waiting. Comparisons so far: {Coordinator.GetSnapshot().TotalRequests}.");
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            await legacy.DisposeAsync();
            await modern.DisposeAsync();
        }
    }
}

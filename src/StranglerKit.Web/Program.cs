using StranglerKit.Core.Diff;
using StranglerKit.Core.Models;
using StranglerKit.Core.Proxy;
using StranglerKit.Core.Simulation;
using StranglerKit.Web.Components;
using StranglerKit.Web.Proxy;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions());
builder.Services.AddSingleton<SemanticJsonDiffEngine>();
builder.Services.AddSingleton<IErpBackendPair, SimulatedErpBackendPair>();
builder.Services.AddSingleton<ShadowTrafficCoordinator>();
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<ProxyOptions>();
    var handler = new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
    return new BackendClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) }, options);
});
builder.Services.AddSingleton<ShadowQueue>();
builder.Services.AddSingleton<ShadowProxy>();
builder.Services.AddHostedService<ShadowWorker>();
builder.Services.AddHealthChecks();

var app = builder.Build();

var proxyOptions = app.Services.GetRequiredService<ProxyOptions>();
var coordinator = app.Services.GetRequiredService<ShadowTrafficCoordinator>();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapHealthChecks("/health");
app.MapGet("/api/migration/snapshot", (ShadowTrafficCoordinator svc) => Results.Ok(svc.GetSnapshot()));

if (proxyOptions.IsConfigured)
{
    coordinator.Configure(new MigrationPolicy
    {
        CanaryWeightPercent = Math.Clamp(proxyOptions.CanaryPercent, 0, 100),
        MinParityThresholdPercent = proxyOptions.MinParityPercent,
        NumericTolerance = proxyOptions.NumericTolerance,
        IgnoredFields = proxyOptions.IgnoredFields.ToHashSet(StringComparer.OrdinalIgnoreCase)
    });

    app.Map("/proxy/{**path}", (HttpContext context, ShadowProxy proxy) =>
    {
        context.Request.Path.StartsWithSegments("/proxy", out var path);
        return proxy.HandleAsync(context, path);
    });
}
else
{
    // Demo mode: seed a healthy baseline so the dashboard has something to show.
    coordinator.SetCanaryWeight(25);
    await coordinator.RunTrafficBurstAsync(25);

    app.MapGet("/demo/erp/jobs/{jobId}/costing", async (string jobId, ShadowTrafficCoordinator svc, CancellationToken ct) =>
    {
        var result = await svc.ExecuteAsync("/erp/jobs/{id}/costing", jobId, ct);
        return Results.Content(result.ResponseJson, "application/json", statusCode: result.StatusCode);
    });

    app.MapPost("/api/migration/burst", async (ShadowTrafficCoordinator svc, int count = 30, CancellationToken ct = default) =>
        Results.Ok(await svc.RunTrafficBurstAsync(Math.Clamp(count, 1, 200), ct)));
}

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;

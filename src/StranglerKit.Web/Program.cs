using StranglerKit.Core.Diff;
using StranglerKit.Core.Proxy;
using StranglerKit.Core.Simulation;
using StranglerKit.Web.Components;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSingleton<SemanticJsonDiffEngine>();
builder.Services.AddSingleton<IErpBackendPair, SimulatedErpBackendPair>();
builder.Services.AddSingleton<ShadowTrafficCoordinator>();
builder.Services.AddHealthChecks();

var app = builder.Build();

// Seed an initial clean baseline run so first-time visitors see live parity metrics immediately
var coordinator = app.Services.GetRequiredService<ShadowTrafficCoordinator>();
coordinator.SetCanaryWeight(25);
await coordinator.RunTrafficBurstAsync(25);

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapHealthChecks("/health");

app.MapGet("/api/migration/snapshot", (ShadowTrafficCoordinator svc) => Results.Ok(svc.GetSnapshot()));

app.MapGet("/proxy/erp/jobs/{jobId}/costing", async (string jobId, ShadowTrafficCoordinator svc, CancellationToken ct) =>
{
    var result = await svc.ExecuteAsync("/erp/jobs/{id}/costing", jobId, ct);
    return Results.Content(result.ResponseJson, "application/json", statusCode: result.StatusCode);
});

app.MapPost("/api/migration/burst", async (ShadowTrafficCoordinator svc, int count = 30, CancellationToken ct = default) =>
    Results.Ok(await svc.RunTrafficBurstAsync(Math.Clamp(count, 1, 200), ct)));

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

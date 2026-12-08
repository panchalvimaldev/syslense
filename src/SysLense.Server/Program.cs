var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

// Phase 0 placeholder endpoint; the Blazor UI arrives in Phase 2.
app.MapGet("/healthz", () => Results.Ok(new { status = "ok", product = "SysLense" }));

await app.RunAsync().ConfigureAwait(false);

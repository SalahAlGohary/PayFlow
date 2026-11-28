using Microsoft.AspNetCore.Mvc;
using PayFlow.AcquirerSimulator;
using PayFlow.Contracts.Acquirer;

// A fake card acquirer. Run one process per acquirer, e.g.:
//   dotnet run --launch-profile Primary     (http://localhost:5101)
//   dotnet run --launch-profile Secondary   (http://localhost:5102)

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o => ContractJson.Configure(o.SerializerOptions));
builder.Services.Configure<AcquirerOptions>(builder.Configuration.GetSection("Acquirer"));
builder.Services.AddSingleton<AcquirerEngine>();
builder.Services.AddProblemDetails();

var app = builder.Build();

// --- Acquirer API (what PayFlow.Api calls) --------------------------------------------------------
app.MapPost("/v1/authorizations",
    (AuthorizeRequest body, [FromHeader(Name = AcquirerHeaders.IdempotencyKey)] string? key,
     AcquirerEngine engine, HttpContext http) =>
        engine.AuthorizeAsync(key, body, http.Response, http.RequestAborted));

app.MapGet("/v1/authorizations/{idempotencyKey}",
    (string idempotencyKey, AcquirerEngine engine) => engine.Lookup(idempotencyKey));

// --- Admin API: fault injection for the demo ------------------------------------------------------
var admin = app.MapGroup("/admin");
admin.MapGet("/settings", (AcquirerEngine engine) => engine.Settings);
admin.MapPut("/settings", (SimulatorSettingsUpdate update, AcquirerEngine engine) => engine.Update(update));
admin.MapGet("/stats", (AcquirerEngine engine) => engine.Stats());
admin.MapPost("/reset", (AcquirerEngine engine) => { engine.Reset(); return Results.NoContent(); });

app.MapGet("/health", (AcquirerEngine engine) => new { acquirer = engine.Name, mode = engine.Settings.Mode });
app.MapGet("/", (AcquirerEngine engine) => $"{engine.Name} acquirer simulator. See /admin/stats");

app.Logger.LogInformation("Acquirer simulator '{Name}' starting", app.Services.GetRequiredService<AcquirerEngine>().Name);
app.Run();

/// <summary>Marker type so tests can host this app with WebApplicationFactory.</summary>
public sealed class AcquirerSimulatorMarker;

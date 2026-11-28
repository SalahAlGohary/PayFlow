using PayFlow.Api.Acquirers;
using PayFlow.Api.Observability;
using PayFlow.Api.Payments;
using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Endpoints;

public sealed record SimulatorView(string Acquirer, bool Reachable, SimulatorStats? Stats, string? Error);

public sealed record DashboardView(
    bool BreakersEnabled,
    IReadOnlyList<CircuitView> Circuits,
    IReadOnlyList<SimulatorView> Simulators,
    IReadOnlyDictionary<string, int> Stats,
    IEnumerable<PaymentView> RecentPayments,
    IReadOnlyList<CircuitEventView> Events);

/// <summary>Circuit inspection / operator overrides, simulator fault injection, and the dashboard feed.</summary>
public static class OperationsEndpoints
{
    public static IEndpointRouteBuilder MapOperationsEndpoints(this IEndpointRouteBuilder app)
    {
        // ---- Circuits -------------------------------------------------------------------------------
        var circuits = app.MapGroup("/api/circuits").WithTags("Circuit breakers");

        circuits.MapGet("/", (AcquirerRegistry registry) => registry.Circuits())
            .WithSummary("Current state of every acquirer circuit breaker");

        circuits.MapGet("/events", (int? limit, CircuitEventLog log) => log.Recent(Math.Clamp(limit ?? 50, 1, 500)))
            .WithSummary("Recent circuit state transitions");

        circuits.MapPost("/{name}/isolate", (string name, AcquirerRegistry registry) =>
            {
                if (registry.Find(name) is not { } client) return Results.NotFound();
                client.Breaker.Isolate("isolated by operator via API");
                return Results.Ok(AcquirerRegistry.ToView(client));
            })
            .WithSummary("Force a circuit open (e.g. planned acquirer maintenance)");

        circuits.MapPost("/{name}/reset", (string name, AcquirerRegistry registry) =>
            {
                if (registry.Find(name) is not { } client) return Results.NotFound();
                client.Breaker.Reset("reset by operator via API");
                return Results.Ok(AcquirerRegistry.ToView(client));
            })
            .WithSummary("Close a circuit and clear its history");

        // ---- Simulators (fault injection) -----------------------------------------------------------
        var simulators = app.MapGroup("/api/simulators").WithTags("Acquirer simulators");

        simulators.MapGet("/", (AcquirerRegistry registry, CancellationToken ct) => GetSimulatorsAsync(registry, ct))
            .WithSummary("Stats and current fault mode of every acquirer simulator");

        simulators.MapPut("/{name}/settings", async (string name, SimulatorSettingsUpdate update, AcquirerRegistry registry, CancellationToken ct) =>
            {
                if (registry.Find(name) is not { } client) return Results.NotFound();
                try
                {
                    return Results.Ok(await client.UpdateSimulatorAsync(update, ct));
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: $"Simulator {name} unreachable", detail: ex.Message);
                }
            })
            .WithSummary("Change a simulator's fault mode: Healthy, Slow, Down or Flaky");

        // ---- Demo / dashboard -----------------------------------------------------------------------
        app.MapPost("/api/demo/reset", async (AcquirerRegistry registry, PaymentStore store, CircuitEventLog log, CancellationToken ct) =>
            {
                store.Clear();
                foreach (var client in registry.ByPriority)
                {
                    client.Breaker.Reset("demo reset");
                    try { await client.ResetSimulatorAsync(ct); } catch { /* simulator may be offline */ }
                }
                log.Clear();
                return Results.NoContent();
            })
            .WithTags("Demo")
            .WithSummary("Clear payments, close all circuits and reset simulators to Healthy");

        app.MapGet("/api/dashboard", async (AcquirerRegistry registry, PaymentStore store, CircuitEventLog log, CancellationToken ct) =>
                new DashboardView(
                    registry.BreakersEnabled,
                    registry.Circuits(),
                    await GetSimulatorsAsync(registry, ct),
                    store.CountsByStatus(),
                    store.List(limit: 40).Select(p => p.ToView()),
                    log.Recent(40)))
            .WithTags("Demo")
            .WithSummary("Everything the dashboard needs in one call");

        return app;
    }

    private static async Task<IReadOnlyList<SimulatorView>> GetSimulatorsAsync(AcquirerRegistry registry, CancellationToken ct)
    {
        var tasks = registry.ByPriority.Select(async client =>
        {
            try
            {
                return new SimulatorView(client.Name, true, await client.GetSimulatorStatsAsync(ct), null);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return new SimulatorView(client.Name, false, null, ex.Message);
            }
        });
        return await Task.WhenAll(tasks);
    }
}

using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayFlow.Api.Acquirers;
using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;

namespace PayFlow.Tests;

/// <summary>
/// Hosts the whole system in memory: two acquirer simulators + PayFlow.Api, wired together
/// through TestServer handlers (no ports). Tuned with small windows and short timers so tests are fast.
/// </summary>
public sealed class PayFlowHost : IAsyncDisposable
{
    private readonly WebApplicationFactory<AcquirerSimulatorMarker> _primary;
    private readonly WebApplicationFactory<AcquirerSimulatorMarker> _secondary;
    private readonly WebApplicationFactory<PayFlowApiMarker> _api;

    public PayFlowHost(int timeoutMs = 300)
    {
        _primary = Simulator("Primary");
        _secondary = Simulator("Secondary");

        _api = new WebApplicationFactory<PayFlowApiMarker>().WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PayFlow:Acquirers:0:TimeoutMs"] = timeoutMs.ToString(),
                ["PayFlow:Acquirers:1:TimeoutMs"] = timeoutMs.ToString(),
                ["PayFlow:CircuitBreaker:SamplingWindowSize"] = "4",
                ["PayFlow:CircuitBreaker:MinimumThroughput"] = "4",
                ["PayFlow:CircuitBreaker:FailureRateThreshold"] = "0.5",
                ["PayFlow:CircuitBreaker:BreakDurationSeconds"] = "1",
                ["PayFlow:Workers:RetryIntervalSeconds"] = "0.2",
                ["PayFlow:Workers:ReconciliationIntervalSeconds"] = "0.2",
                ["PayFlow:Workers:ReconciliationGraceSeconds"] = "0.2",
            }));
            b.ConfigureTestServices(services =>
            {
                // Route each acquirer's named HttpClient into its in-memory simulator.
                services.AddHttpClient(AcquirerClient.HttpClientName("Primary"))
                    .ConfigurePrimaryHttpMessageHandler(() => _primary.Server.CreateHandler());
                services.AddHttpClient(AcquirerClient.HttpClientName("Secondary"))
                    .ConfigurePrimaryHttpMessageHandler(() => _secondary.Server.CreateHandler());
            });
        });

        Api = _api.CreateClient();
    }

    public HttpClient Api { get; }

    private static WebApplicationFactory<AcquirerSimulatorMarker> Simulator(string name) =>
        new WebApplicationFactory<AcquirerSimulatorMarker>().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Acquirer:Name"] = name,
                ["Acquirer:LatencyMs"] = "5",
                ["Acquirer:SlowDelayMs"] = "3000",
            })));

    // ---- helpers ------------------------------------------------------------------------------------

    public async Task<(HttpResponseMessage Response, PaymentView Payment)> PayAsync(
        string cardToken = "tok_visa", decimal amount = 25.00m, string? idempotencyKey = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new CreatePaymentRequest("TestShop", amount, "EUR", cardToken), options: ContractJson.Options)
        };
        if (idempotencyKey is not null) message.Headers.Add(AcquirerHeaders.IdempotencyKey, idempotencyKey);
        var response = await Api.SendAsync(message);
        var payment = response.IsSuccessStatusCode
            ? (await response.Content.ReadFromJsonAsync<PaymentView>(ContractJson.Options))!
            : null!;
        return (response, payment);
    }

    public async Task SetModeAsync(string acquirer, SimulatorMode mode)
    {
        var response = await Api.PutAsJsonAsync($"/api/simulators/{acquirer}/settings",
            new SimulatorSettingsUpdate(mode, null, null, null), ContractJson.Options);
        response.EnsureSuccessStatusCode();
    }

    public async Task<CircuitView> CircuitAsync(string name) =>
        (await Api.GetFromJsonAsync<List<CircuitView>>("/api/circuits", ContractJson.Options))!.Single(c => c.Name == name);

    public async Task<List<CircuitEventView>> EventsAsync() =>
        (await Api.GetFromJsonAsync<List<CircuitEventView>>("/api/circuits/events", ContractJson.Options))!;

    public async Task<PaymentView> GetPaymentAsync(string id) =>
        (await Api.GetFromJsonAsync<PaymentView>($"/api/payments/{id}", ContractJson.Options))!;

    public async Task<SimulatorStats> SimulatorStatsAsync(string acquirer)
    {
        var client = acquirer == "Primary" ? _primary.CreateClient() : _secondary.CreateClient();
        return (await client.GetFromJsonAsync<SimulatorStats>("/admin/stats", ContractJson.Options))!;
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition, string because, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail($"Timed out waiting until {because}");
    }

    public async ValueTask DisposeAsync()
    {
        await _api.DisposeAsync();
        await _primary.DisposeAsync();
        await _secondary.DisposeAsync();
    }
}

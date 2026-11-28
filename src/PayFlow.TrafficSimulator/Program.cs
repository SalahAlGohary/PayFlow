using System.Diagnostics;
using System.Net.Http.Json;
using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;

// Drives PayFlow.Api over HTTP like real checkout traffic, and injects faults into the acquirer simulators.
//
//   dotnet run                               -> scripted incident (about 1 minute)
//   dotnet run -- load --rate 5 --seconds 60 -> steady traffic; break things from the dashboard meanwhile
//   add --api http://host:port to target another API address (default http://localhost:5100)

var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "incident";
var apiUrl = Arg("--api", "http://localhost:5100");
var http = new HttpClient { BaseAddress = new Uri(apiUrl), Timeout = TimeSpan.FromSeconds(30) };
var traffic = new Traffic(http);

try
{
    await http.GetAsync("/health");
}
catch (HttpRequestException)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"PayFlow.Api is not reachable at {apiUrl}. Start it first (see README: run-all.ps1).");
    Console.ResetColor();
    return 1;
}

switch (command)
{
    case "incident":
        await RunIncidentAsync();
        break;
    case "load":
        await RunLoadAsync(double.Parse(Arg("--rate", "5")), int.Parse(Arg("--seconds", "60")));
        break;
    default:
        Console.WriteLine("Usage: dotnet run -- [incident | load --rate 5 --seconds 60] [--api http://localhost:5100]");
        return 2;
}
return 0;

// ---------------------------------------------------------------------------------------------------

async Task RunIncidentAsync()
{
    Ui.Title($"Scripted acquirer incident against {apiUrl}");
    await http.PostAsync("/api/demo/reset", null);
    var clock = Stopwatch.StartNew();
    using var status = new StatusTicker(http, clock);

    await Phase("1. Business as usual: both acquirers healthy", 6, rate: 4);

    await SetMode("Primary", SimulatorMode.Slow);
    await Phase("2. Primary overloaded: it charges cards but answers too late -> timeouts", 8, rate: 4,
        "Watch: ~5 timeouts trip the Primary circuit, then traffic fails over to Secondary instantly.");

    await SetMode("Secondary", SimulatorMode.Down);
    await Phase("3. Secondary goes down too (HTTP 503): total outage", 6, rate: 4,
        "Watch: Secondary trips; payments are QUEUED in ~0 ms instead of shoppers waiting on two dead services.");

    await SetMode("Secondary", SimulatorMode.Healthy);
    await SetMode("Primary", SimulatorMode.Down);
    await Phase("4. Secondary recovers, Primary now hard down (503)", 14, rate: 4,
        "Watch: after the 10 s break each circuit goes HALF-OPEN. Secondary's trial passes, Primary's fails. Queue drains via Secondary.");

    await SetMode("Primary", SimulatorMode.Healthy);
    await Phase("5. Primary recovers", 14, rate: 4,
        "Watch: Primary's trial call succeeds, traffic returns to it, and reconciliation resolves the timed-out payments.");

    Ui.Phase("6. Traffic stopped: waiting for retry + reconciliation workers to drain");
    await traffic.DrainAsync();
    for (var i = 0; i < 40; i++)
    {
        var s = await Stats();
        if (s["Queued"] == 0 && s["PendingReconciliation"] == 0 && s["Processing"] == 0) break;
        await Task.Delay(1000);
    }
    status.Dispose();

    await PrintReportAsync(clock.Elapsed);
}

async Task RunLoadAsync(double rate, int seconds)
{
    Ui.Title($"Steady load: {rate}/s for {seconds}s against {apiUrl}");
    Ui.Note($"Open {apiUrl} in a browser and flip the simulators between Healthy / Slow / Down / Flaky.");
    var clock = Stopwatch.StartNew();
    using (new StatusTicker(http, clock))
    {
        await traffic.RunAsync(TimeSpan.FromSeconds(seconds), rate);
        await traffic.DrainAsync();
    }
    await PrintReportAsync(clock.Elapsed);
}

async Task Phase(string title, int seconds, double rate, string? hint = null)
{
    Ui.Phase(title);
    if (hint is not null) Ui.Note(hint);
    await traffic.RunAsync(TimeSpan.FromSeconds(seconds), rate);
}

async Task SetMode(string acquirer, SimulatorMode mode)
{
    var response = await http.PutAsJsonAsync($"/api/simulators/{acquirer}/settings",
        new SimulatorSettingsUpdate(mode, null, null, null), ContractJson.Options);
    Ui.Fault($"{acquirer} simulator -> {mode}{(response.IsSuccessStatusCode ? "" : $" (FAILED: {(int)response.StatusCode})")}");
}

async Task<Dictionary<string, int>> Stats() =>
    (await http.GetFromJsonAsync<Dictionary<string, int>>("/api/payments/stats", ContractJson.Options))!;

async Task PrintReportAsync(TimeSpan elapsed)
{
    var payments = (await http.GetFromJsonAsync<List<PaymentView>>("/api/payments?limit=1000", ContractJson.Options))!;
    var circuits = (await http.GetFromJsonAsync<List<CircuitView>>("/api/circuits", ContractJson.Options))!;
    var events = (await http.GetFromJsonAsync<List<CircuitEventView>>("/api/circuits/events?limit=100", ContractJson.Options))!;

    Ui.Title("REPORT");
    Console.WriteLine($"  Duration                 : {elapsed.TotalSeconds:0}s, {payments.Count} payments, {traffic.Sent} requests sent");
    foreach (var group in payments.GroupBy(p => p.Status).OrderBy(g => g.Key))
        Console.WriteLine($"  {group.Key,-24} : {group.Count()}");

    var retried = payments.Count(p => p.RetryCount > 0 && p.Status is PaymentStatus.Approved or PaymentStatus.Declined);
    var reconciled = payments.Where(p => p.StatusDetail?.Contains("reconciliation") == true).ToList();
    Console.WriteLine($"  Saved by retry queue     : {retried}  (queued during the outage, approved later)");
    Console.WriteLine($"  Resolved by reconciliation: {reconciled.Count}  (timed out, outcome later confirmed with the acquirer)");
    Console.WriteLine($"  Client latency avg / p95 : {traffic.AverageMs:0} ms / {traffic.P95Ms:0} ms");

    Console.WriteLine();
    Console.WriteLine("  Circuits:");
    foreach (var c in circuits)
        Console.WriteLine($"    {c.Name,-10} {c.State,-9} calls let through {c.TotalCalls,4}, failures {c.TotalFailures,3}, fast-failed {c.RejectedCalls,4}");

    Console.WriteLine();
    Console.WriteLine("  Circuit transitions:");
    foreach (var e in Enumerable.Reverse(events))
        Ui.Transition(e);

    if (reconciled.FirstOrDefault() is { } sample)
    {
        Console.WriteLine();
        Console.WriteLine($"  Example of a reconciled payment ({sample.Id}, {sample.Amount:0.00} {sample.Currency}):");
        foreach (var a in sample.Attempts)
            Console.WriteLine($"    {a.At.ToLocalTime():HH:mm:ss.fff}  {a.Acquirer,-10} {a.Result}");
        Console.WriteLine($"    final: {sample.Status} ({sample.StatusDetail})");
    }
    Console.WriteLine();
}

string Arg(string name, string fallback)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}

// ---------------------------------------------------------------------------------------------------

/// <summary>Fires payments at a fixed rate without waiting for each answer (like real, concurrent shoppers).</summary>
sealed class Traffic(HttpClient http)
{
    private static readonly string[] Merchants = ["CoffeeHub", "MetroRail", "BookNook", "GroceryGo", "StreamFlix", "FuelUp", "PharmaPlus"];
    private readonly List<Task> _inFlight = [];
    private readonly List<double> _latencies = [];
    private readonly Random _rng = new(42);
    private int _sent;

    public int Sent => _sent;
    public double AverageMs { get { lock (_latencies) return _latencies.Count == 0 ? 0 : _latencies.Average(); } }
    public double P95Ms
    {
        get
        {
            lock (_latencies)
            {
                if (_latencies.Count == 0) return 0;
                var sorted = _latencies.Order().ToList();
                return sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1];
            }
        }
    }

    public async Task RunAsync(TimeSpan duration, double ratePerSecond)
    {
        var interval = TimeSpan.FromSeconds(1 / ratePerSecond);
        var end = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < end)
        {
            lock (_inFlight) _inFlight.Add(SendOneAsync());
            await Task.Delay(interval);
        }
    }

    public async Task DrainAsync()
    {
        Task[] pending;
        lock (_inFlight) pending = [.. _inFlight];
        await Task.WhenAll(pending);
    }

    private async Task SendOneAsync()
    {
        CreatePaymentRequest request;
        lock (_rng)
        {
            var r = _rng.NextDouble();
            var token = r < 0.9 ? "tok_visa" : r < 0.95 ? "tok_insufficient_funds" : "tok_do_not_honor";
            request = new CreatePaymentRequest(Merchants[_rng.Next(Merchants.Length)],
                Math.Round((decimal)(5 + _rng.NextDouble() * 195), 2), "EUR", token);
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(request, options: ContractJson.Options)
        };
        message.Headers.Add(AcquirerHeaders.IdempotencyKey, Guid.NewGuid().ToString());
        Interlocked.Increment(ref _sent);

        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await http.SendAsync(message);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  request failed: {ex.Message}");
        }
        lock (_latencies) _latencies.Add(sw.Elapsed.TotalMilliseconds);
    }
}

/// <summary>Prints one status line per second: circuit states + payment counts.</summary>
sealed class StatusTicker : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public StatusTicker(HttpClient http, Stopwatch clock)
    {
        _loop = Task.Run(async () =>
        {
            string? lastEvent = null;
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var circuits = await http.GetFromJsonAsync<List<CircuitView>>("/api/circuits", ContractJson.Options, _cts.Token);
                    var stats = await http.GetFromJsonAsync<Dictionary<string, int>>("/api/payments/stats", ContractJson.Options, _cts.Token);
                    var events = await http.GetFromJsonAsync<List<CircuitEventView>>("/api/circuits/events?limit=10", ContractJson.Options, _cts.Token);

                    // Print new transitions as they happen.
                    var fresh = events!.TakeWhile(e => $"{e.At:o}{e.Circuit}{e.To}" != lastEvent).Reverse().ToList();
                    if (events!.Count > 0) lastEvent = $"{events[0].At:o}{events[0].Circuit}{events[0].To}";
                    foreach (var e in fresh) Ui.Transition(e);

                    Ui.Status(clock.Elapsed, circuits!, stats!);
                    await Task.Delay(1000, _cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (HttpRequestException) { await Task.Delay(1000); }
            }
        });
    }

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
    }
}

static class Ui
{
    private static readonly object Gate = new();

    public static void Title(string text) => Write(ConsoleColor.White, $"\n{new string('=', 110)}\n  {text}\n{new string('=', 110)}\n");
    public static void Phase(string text) => Write(ConsoleColor.Cyan, $"\n--- {text} {new string('-', Math.Max(0, 105 - text.Length))}\n");
    public static void Note(string text) => Write(ConsoleColor.DarkGray, $"    {text}\n");
    public static void Fault(string text) => Write(ConsoleColor.Magenta, $"    >> fault injection: {text}\n");

    public static void Transition(CircuitEventView e)
    {
        var color = e.To switch { "Open" => ConsoleColor.Red, "HalfOpen" => ConsoleColor.Yellow, "Isolated" => ConsoleColor.Magenta, _ => ConsoleColor.Green };
        Write(color, $"    *** {e.At.ToLocalTime():HH:mm:ss} CIRCUIT {e.Circuit}: {e.From} -> {e.To}  ({e.Reason})\n");
    }

    public static void Status(TimeSpan at, List<CircuitView> circuits, Dictionary<string, int> s)
    {
        lock (Gate)
        {
            Console.Write($"  [{at.TotalSeconds,4:0}s] ");
            foreach (var c in circuits)
            {
                Console.ForegroundColor = c.State switch { "Closed" => ConsoleColor.Green, "Open" => ConsoleColor.Red, "HalfOpen" => ConsoleColor.Yellow, _ => ConsoleColor.Gray };
                var retry = c.State == "Open" && c.RetryAfterSeconds is { } r ? $" {r:0}s" : "";
                Console.Write($"{c.Name}={c.State}{retry,-4} ");
                Console.ResetColor();
            }
            Console.WriteLine($"| approved {s["Approved"],3}  declined {s["Declined"],2}  queued {s["Queued"],2}  pending-recon {s["PendingReconciliation"],2}  failed {s["Failed"]}");
        }
    }

    private static void Write(ConsoleColor color, string text)
    {
        lock (Gate)
        {
            Console.ForegroundColor = color;
            Console.Write(text);
            Console.ResetColor();
        }
    }
}

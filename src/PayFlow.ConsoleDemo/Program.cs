using System.Diagnostics;
using PaymentsPoc.Payments;
using PayFlow.Resilience;

// ---------------------------------------------------------------------------------------------
// Scenario: an online checkout ("PayFlow") routes card payments to two acquirers.
// We replay a realistic incident timeline and watch the circuit breakers react.
//
//   dotnet run                 -> with circuit breakers
//   dotnet run -- --no-breaker -> same incident, no breakers (compare the summary)
// ---------------------------------------------------------------------------------------------

var useBreaker = !args.Contains("--no-breaker");
var breakDuration = TimeSpan.FromSeconds(3);
var callTimeout = TimeSpan.FromMilliseconds(400);
var clock = Stopwatch.StartNew();

var primary = new SimulatedAcquirer("Primary", latencyMs: 60);
var secondary = new SimulatedAcquirer("Secondary", latencyMs: 90);

CircuitBreaker NewBreaker(string name)
{
    var breaker = new CircuitBreaker(new CircuitBreakerOptions
    {
        Name = name,
        Enabled = useBreaker,
        SamplingWindowSize = 6,
        MinimumThroughput = 4,
        FailureRateThreshold = 0.5,
        BreakDuration = breakDuration,
        HalfOpenPermittedCalls = 1,
        // Only technical failures count. Declines are normal answers from a healthy acquirer.
        ShouldCountAsFailure = ex => ex is AcquirerUnavailableException or AcquirerTimeoutException
    });
    breaker.StateChanged += (b, from, to, reason) => Out.StateChange(clock.Elapsed, b.Name, from, to, reason);
    return breaker;
}

var primaryClient = new AcquirerClient(primary, NewBreaker("Primary"), callTimeout);
var secondaryClient = new AcquirerClient(secondary, NewBreaker("Secondary"), callTimeout);
var payments = new PaymentService([primaryClient, secondaryClient]);

var results = new List<PaymentResult>();
var rng = new Random(7);
string[] merchants = ["CoffeeHub", "MetroRail", "BookNook", "GroceryGo", "StreamFlix", "FuelUp"];
var seq = 0;

async Task Send(int count, params string[] cardTokens)
{
    for (var i = 0; i < count; i++)
    {
        var token = i < cardTokens.Length ? cardTokens[i] : "tok_visa";
        var request = new PaymentRequest(
            $"PAY-{++seq:0000}",
            merchants[rng.Next(merchants.Length)],
            Math.Round((decimal)(rng.NextDouble() * 200 + 5), 2),
            "EUR",
            token);
        var result = await payments.AuthorizeAsync(request);
        results.Add(result);
        Out.Payment(clock.Elapsed, result);
        await Task.Delay(100); // shoppers arriving
    }
}

async Task Wait(TimeSpan delay, string why)
{
    Out.Note($"... {delay.TotalSeconds:0.#}s pass ({why})");
    await Task.Delay(delay);
}

Out.Title(useBreaker
    ? "PayFlow checkout WITH circuit breakers"
    : "PayFlow checkout WITHOUT circuit breakers (--no-breaker)");
Out.Note($"call timeout {callTimeout.TotalMilliseconds:0} ms | trip at >=50% failures of last 6 calls (min 4) | break {breakDuration.TotalSeconds:0}s");

Out.Phase("1. Business as usual: both acquirers healthy");
await Send(6, "tok_visa", "tok_visa", "tok_insufficient_funds", "tok_visa", "tok_stolen_card");

Out.Phase("2. Primary acquirer gets overloaded: requests start timing out");
primary.Health = AcquirerHealth.Slow;
await Send(6);

Out.Phase("3. Secondary acquirer goes down too (HTTP 503): total outage");
secondary.Health = AcquirerHealth.Down;
await Send(5);

Out.Phase("4. Secondary recovers; Primary is now hard down (503)");
secondary.Health = AcquirerHealth.Healthy;
primary.Health = AcquirerHealth.Down;
await Wait(breakDuration + TimeSpan.FromMilliseconds(200), "break duration elapses");
await Send(4);

Out.Phase("5. Primary recovers");
primary.Health = AcquirerHealth.Healthy;
await Wait(breakDuration + TimeSpan.FromMilliseconds(200), "break duration elapses");
await Send(4);

Out.Phase("6. Store-and-forward: replay payments queued during the outage");
var queued = payments.RetryQueue.ToList();
payments.RetryQueue.Clear();
foreach (var request in queued)
{
    var replay = await payments.AuthorizeAsync(request);
    Out.Payment(clock.Elapsed, replay, replayed: true);
    // Count the final outcome of the replayed payment instead of "Queued".
    var index = results.FindIndex(r => r.Request.PaymentId == request.PaymentId);
    results[index] = replay;
}

Out.Summary(useBreaker, clock.Elapsed, results, queued.Count,
    payments.ReconciliationQueue.Count, [(primary, primaryClient), (secondary, secondaryClient)]);

// ---------------------------------------------------------------------------------------------

static class Out
{
    public static void Title(string text)
    {
        Console.WriteLine();
        Write(ConsoleColor.White, new string('=', 100) + "\n" + "  " + text + "\n" + new string('=', 100) + "\n");
    }

    public static void Phase(string text)
    {
        Console.WriteLine();
        Write(ConsoleColor.Cyan, $"--- {text} " + new string('-', Math.Max(0, 95 - text.Length)) + "\n");
    }

    public static void Note(string text) => Write(ConsoleColor.DarkGray, $"  {text}\n");

    public static void StateChange(TimeSpan at, string name, CircuitState from, CircuitState to, string reason)
    {
        var color = to switch
        {
            CircuitState.Open => ConsoleColor.Red,
            CircuitState.HalfOpen => ConsoleColor.Yellow,
            _ => ConsoleColor.Green
        };
        Write(color, $"  [{at.TotalSeconds,5:0.00}s] *** CIRCUIT {name}: {Label(from)} -> {Label(to)}  ({reason})\n");
    }

    public static void Payment(TimeSpan at, PaymentResult r, bool replayed = false)
    {
        var (color, label) = r.Outcome switch
        {
            PaymentOutcome.Approved => (ConsoleColor.Green, "APPROVED"),
            PaymentOutcome.Declined => (ConsoleColor.DarkYellow, "DECLINED"),
            PaymentOutcome.Queued => (ConsoleColor.Magenta, "QUEUED"),
            _ => (ConsoleColor.Red, "PENDING-RECON")
        };
        Console.Write($"  [{at.TotalSeconds,5:0.00}s] {r.Request.PaymentId} {r.Request.Merchant,-10} {r.Request.Amount,7:0.00} EUR  ");
        Write(color, $"{label,-13}");
        var via = r.Acquirer is null ? "" : $" via {r.Acquirer}";
        Console.Write($"{via,-14} {r.Elapsed.TotalMilliseconds,4:0} ms  {(replayed ? "[replay] " : "")}{r.Detail}");
        if (r.Route.Count > 0)
            Write(ConsoleColor.DarkGray, $"   <- {string.Join(" | ", r.Route)}");
        Console.WriteLine();
    }

    public static void Summary(bool useBreaker, TimeSpan total, List<PaymentResult> results, int replayed,
        int pendingRecon, (SimulatedAcquirer Acquirer, AcquirerClient Client)[] acquirers)
    {
        Console.WriteLine();
        Write(ConsoleColor.White, new string('=', 100) + "\n");
        Write(ConsoleColor.White, $"  SUMMARY ({(useBreaker ? "with" : "WITHOUT")} circuit breakers)\n");
        Write(ConsoleColor.White, new string('=', 100) + "\n");
        Console.WriteLine($"  Payments                       : {results.Count}");
        Console.WriteLine($"  Approved / Declined            : {results.Count(r => r.Outcome == PaymentOutcome.Approved)} / {results.Count(r => r.Outcome == PaymentOutcome.Declined)}");
        Console.WriteLine($"  Queued during outage, replayed : {replayed}");
        Write(ConsoleColor.Red, $"  Pending reconciliation         : {pendingRecon}   (timed out: card may be charged, needs manual/ops follow-up)\n");
        Console.WriteLine($"  Shopper wait, avg / worst      : {results.Average(r => r.Elapsed.TotalMilliseconds):0} ms / {results.Max(r => r.Elapsed.TotalMilliseconds):0} ms");
        foreach (var (acquirer, client) in acquirers)
            Console.WriteLine($"  {acquirer.Name,-9} acquirer            : {acquirer.CallsReceived} calls received, {acquirer.CallsWhileUnhealthy} while unhealthy, {client.Breaker.Snapshot().RejectedCalls} fast-failed by breaker");
        Console.WriteLine($"  Total run time                 : {total.TotalSeconds:0.0}s");
        Console.WriteLine();
    }

    private static string Label(CircuitState s) => s switch
    {
        CircuitState.HalfOpen => "HALF-OPEN",
        _ => s.ToString().ToUpperInvariant()
    };

    private static void Write(ConsoleColor color, string text)
    {
        var previous = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ForegroundColor = previous;
    }
}

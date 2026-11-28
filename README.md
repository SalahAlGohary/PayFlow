# PayFlow: Circuit Breakers in Card Payments

A complete, runnable example of the **circuit breaker** pattern in a fintech setting. A payments API routes card authorizations to two **acquirers** (the processors that talk to Visa or Mastercard and the card's bank). When an acquirer has an incident, each acquirer's own breaker trips, traffic fails over, payments are queued and retried, and timed-out payments are reconciled. Nobody is charged twice.

```
                         ┌──────────────────────────── PayFlow.Api :5100 ─────────────────────────────┐
 Shoppers / Dashboard    │                                                                            │
 TrafficSimulator  ───►  │  POST /api/payments ─► PaymentOrchestrator ─► [breaker] Primary  ──────────┼──► AcquirerSimulator :5101
                         │                              │                                             │
                         │                              ├─(open/503)─► [breaker] Secondary ───────────┼──► AcquirerSimulator :5102
                         │                              │                                             │
                         │                              ├─(both unavailable)─► Queued ◄── RetryQueueWorker
                         │                              └─(timeout)──────────► PendingReconciliation ◄── ReconciliationWorker
                         └────────────────────────────────────────────────────────────────────────────┘
```

## Quick start

Requirements: the .NET 10 SDK.

```powershell
.\run-all.ps1
```

This builds everything and opens three windows (Primary acquirer, Secondary acquirer, and the API), then opens the **dashboard** at http://localhost:5100. From the dashboard you can:

- send payments, or start auto traffic,
- switch each acquirer simulator between **Healthy / Slow / Down / Flaky**,
- watch each breaker's state, failure-rate meter and countdown to its trial call,
- isolate or reset a circuit like an operator would,
- follow every payment's route and every circuit transition.

Scripted incident from the terminal (about 1 minute, with a report at the end):

```powershell
dotnet run --project src\PayFlow.TrafficSimulator
```

Steady load, while you break things from the dashboard:

```powershell
dotnet run --project src\PayFlow.TrafficSimulator -- load --rate 5 --seconds 120
```

The same system with breakers turned off, for comparison:

```powershell
.\run-all.ps1 -NoBreaker
```

Tests (21: breaker unit tests plus end-to-end flows hosted in memory):

```powershell
dotnet test
```

## What a circuit breaker is

```mermaid
stateDiagram-v2
    [*] --> Closed
    Closed --> Open: failure rate >= threshold<br/>(last N calls, min throughput met)
    Open --> HalfOpen: break duration elapsed
    HalfOpen --> Closed: trial call(s) succeed
    HalfOpen --> Open: trial call fails
    Closed --> Isolated: operator
    Isolated --> Closed: operator reset
```

| State | Calls go through? | Meaning |
|---|---|---|
| **Closed** | Yes | Normal. Outcomes are recorded in a sliding window. |
| **Open** | No, they fail instantly (`CircuitOpenException`) | The dependency is considered sick. Callers use a fallback right away instead of waiting for a timeout. |
| **Half-open** | Only the trial call(s) | "Are you back?" Success closes the circuit, failure starts another break. |
| **Isolated** | No | An operator took the acquirer out of rotation, e.g. for planned maintenance. |

Without a breaker, every request to a sick dependency waits for the full timeout, keeps hammering a system that is trying to recover, and ties up your own threads and connections. With one, after a handful of failures you stop calling it, use your fallback immediately, and check back periodically.

## The incident, measured

Same traffic (185 payments over 48 s, 4/s) and the same scripted faults, taken from real runs of `PayFlow.TrafficSimulator`:

| Phase | Fault |
|---|---|
| 1 | All healthy |
| 2 | Primary **Slow**: it charges cards but answers after 5 s, while our timeout is 800 ms |
| 3 | Secondary **Down** too (HTTP 503) |
| 4 | Secondary recovers, Primary **Down** (503) |
| 5 | Primary recovers |

| | With breakers | Without |
|---|---|---|
| Approved / declined at the end | 169 / 16 | 169 / 16 |
| **Payments with unknown outcome (needed reconciliation)** | **9** | **54** |
| Calls sent to a sick acquirer | 15 | 108 |
| Shopper latency, average / p95 | **98 ms / 140 ms** | 303 ms / 813 ms |
| Queued during total outage, completed later by the retry worker | 43 | 0 |

Both runs end with every payment resolved, because the reconciliation worker is a strong safety net. The difference is how much damage that net has to absorb. Without breakers, every payment during the Primary slowdown waits 800 ms, ends in an unknown state, and needs follow-up. With breakers, only the few calls needed to detect the problem do.

Circuit transitions from the run with breakers:

```
Primary:   Closed -> Open      5 of the last 10 calls failed (50% >= 50%); last error: no response within 800 ms
Secondary: Closed -> Open      5 of the last 10 calls failed (50% >= 50%); last error: HTTP 503
Primary:   Open -> HalfOpen    break of 10s elapsed, letting 1 trial call through
Primary:   HalfOpen -> Open    trial call failed: no response within 800 ms
Secondary: Open -> HalfOpen -> Closed   trial call succeeded           (queue drains via Secondary)
Primary:   Open -> HalfOpen -> Open     trial call failed: HTTP 503
Primary:   Open -> HalfOpen -> Closed   trial call succeeded           (traffic returns to Primary)
```

## Payment-specific rules built into the code

1. **Business declines are not failures.** "51 Insufficient funds" is a healthy acquirer giving a valid answer. If declines counted, a burst of declined cards (for example a card-testing attack) would take your payments offline. 4xx errors (our own bad requests) are ignored too. See `AcquirerClient.IsDependencyFailure`.
2. **Classify every failure by whether money may have moved:**

   | What happened | Was the card charged? | What PayFlow does |
   |---|---|---|
   | Circuit open | No, nothing was sent | Try the next acquirer |
   | 503 / 429 / connection refused | No, rejected before processing | Try the next acquirer |
   | Timeout / 500 / 502 / 504 / connection dropped | **Maybe** | **Stop.** Mark `PendingReconciliation`. Never fail over, because that risks a double charge |
   | All acquirers unavailable | No | `Queued`, retried by `RetryQueueWorker` |

3. **Idempotency everywhere.** Merchants can send `Idempotency-Key` to PayFlow, and PayFlow sends its payment id as `Idempotency-Key` to the acquirer. A retry can never charge twice.
4. **Reconciliation.** `ReconciliationWorker` asks the acquirer that timed out, via `GET /v1/authorizations/{key}`, what really happened. Found means it did charge, so PayFlow records the result. Not found means it never processed the payment, so it is safe to queue again. In production you also match against the acquirer's settlement files.
5. **One breaker per acquirer.** Primary's outage never blocks Secondary.
6. **Background workers respect the breakers.** The retry worker doesn't run while every circuit is open, so recovering acquirers aren't flooded with the backlog.
7. **Shopper disconnects don't cancel acquirer calls.** Otherwise PayFlow would create unknown outcomes itself.

## Projects

| Project | What it is |
|---|---|
| `src/PayFlow.Resilience` | The circuit breaker: thread-safe, count-based sliding window, minimum throughput, half-open trial calls, operator isolate/reset, snapshots and state-change events. No dependencies. |
| `src/PayFlow.Api` | The payments API. `Acquirers/` holds the HTTP client per acquirer (timeout, failure classification, breaker) and the registry. `Payments/` holds the orchestrator (routing, failover, queue, reconciliation) and the store. `Workers/` holds the retry and reconciliation background services. `wwwroot/` holds the dashboard. |
| `src/PayFlow.AcquirerSimulator` | A fake acquirer: idempotent authorizations, issuer decline rules, status lookup, and runtime fault injection. Run it twice, with the launch profiles `Primary` (:5101) and `Secondary` (:5102). |
| `src/PayFlow.TrafficSimulator` | Load generator and scripted incident runner with a live status line and a final report. |
| `src/PayFlow.Contracts` | DTOs shared by the API, simulator, traffic generator and tests. |
| `src/PayFlow.ConsoleDemo` | The original single-process demo (no HTTP), handy for reading the flow in one file. `dotnet run --project src\PayFlow.ConsoleDemo [-- --no-breaker]` |
| `tests/PayFlow.Tests` | 12 breaker unit tests (with a manual clock) and 9 end-to-end tests that host the API and both simulators in memory. |

## API

OpenAPI document: http://localhost:5100/openapi/v1.json. Ready-made requests are in `src/PayFlow.Api/PayFlow.Api.http`.

| Method & path | Purpose |
|---|---|
| `POST /api/payments` | Authorize. Optional `Idempotency-Key` header. Returns **201** with a final answer (Approved / Declined / Failed), or **202** when the final status comes later (Queued / PendingReconciliation). |
| `GET /api/payments/{id}` | A payment and every routing attempt |
| `GET /api/payments?status=&limit=` | List payments |
| `GET /api/payments/stats` | Counts by status |
| `GET /api/circuits` | Breaker state, failure window, retry countdown, counters |
| `GET /api/circuits/events` | State transitions |
| `POST /api/circuits/{name}/isolate` · `/reset` | Operator overrides |
| `GET /api/simulators` · `PUT /api/simulators/{name}/settings` | Simulator stats and fault injection: `{ "mode": "Healthy" \| "Slow" \| "Down" \| "Flaky", "flakyFailureRate": 0.5 }` |
| `POST /api/demo/reset` | Clear payments, close circuits, heal simulators |

Test cards: `tok_visa` (approve), `tok_insufficient_funds` (51), `tok_do_not_honor` (05), `tok_stolen_card` (43), `tok_expired_card` (54), and any amount over 10,000 (61).

## Configuration (`src/PayFlow.Api/appsettings.json`)

| Setting | Demo value | Typical production value |
|---|---|---|
| `Acquirers[].TimeoutMs` | 800 | 2,000–10,000 (card networks allow several seconds) |
| `CircuitBreaker.SamplingWindowSize` | 10 calls | 50–100 calls, or a 10–30 s time window |
| `CircuitBreaker.FailureRateThreshold` | 0.5 | 0.3–0.5 |
| `CircuitBreaker.MinimumThroughput` | 5 | 10–20 |
| `CircuitBreaker.BreakDurationSeconds` | 10 | 15–60 |
| `CircuitBreaker.HalfOpenPermittedCalls` | 1 | 1–5 |
| `CircuitBreakersEnabled` | true | true. Set it to false only to see what goes wrong without breakers |

## Going to production

- The hand-written breaker is here so you can read every line. In .NET, use **Polly v8** through `Microsoft.Extensions.Http.Resilience` (`AddResilienceHandler(...).AddTimeout(...).AddCircuitBreaker(...)` with a `ShouldHandle` that matches `IsDependencyFailure`). On the JVM, use Resilience4j.
- Replace the in-memory `PaymentStore` with a database. Write the payment row **before** calling the acquirer (outbox style), so a crash mid-call is still reconcilable.
- Export breaker state as metrics and page on-call when an acquirer circuit opens. Run multiple API instances. Each keeps its own breaker state, which is normal and is how Polly and Resilience4j behave.
- Scope breakers more finely if your acquirer can fail partially: per acquirer **and** card scheme, region or merchant category.

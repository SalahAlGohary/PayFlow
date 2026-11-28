using PayFlow.Resilience;

namespace PaymentsPoc.Payments;

public sealed record PaymentRequest(
    string PaymentId,        // also used as the idempotency key sent to the acquirer
    string Merchant,
    decimal Amount,
    string Currency,
    string CardToken);

public enum AuthorizationStatus { Approved, Declined }

public sealed record AuthorizationResponse(
    AuthorizationStatus Status,
    string Acquirer,
    string? AuthCode,
    string? DeclineReason);

/// <summary>The acquirer refused the request before processing it (HTTP 503, connection refused). Safe to try elsewhere.</summary>
public sealed class AcquirerUnavailableException(string acquirer, string detail)
    : Exception($"{acquirer}: {detail}");

/// <summary>We gave up waiting. The acquirer MAY have charged the card. The outcome is unknown.</summary>
public sealed class AcquirerTimeoutException(string acquirer, TimeSpan timeout)
    : Exception($"{acquirer}: no response within {timeout.TotalMilliseconds:0} ms");

public enum AcquirerHealth { Healthy, Slow, Down }

/// <summary>
/// Stand-in for a real card acquirer / payment processor API (Adyen, Worldpay, Checkout.com, a local bank switch...).
/// Health can be changed at runtime to simulate incidents.
/// </summary>
public sealed class SimulatedAcquirer(string name, int latencyMs)
{
    private int _callsReceived;
    private int _callsWhileUnhealthy;

    public string Name { get; } = name;
    public AcquirerHealth Health { get; set; } = AcquirerHealth.Healthy;
    public int CallsReceived => _callsReceived;
    public int CallsWhileUnhealthy => _callsWhileUnhealthy;

    public async Task<AuthorizationResponse> AuthorizeAsync(PaymentRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _callsReceived);
        var health = Health;
        if (health != AcquirerHealth.Healthy)
            Interlocked.Increment(ref _callsWhileUnhealthy);

        switch (health)
        {
            case AcquirerHealth.Down:
                await Task.Delay(30, ct);
                throw new AcquirerUnavailableException(Name, "HTTP 503 Service Unavailable");

            case AcquirerHealth.Slow:
                // Overloaded: it might still be processing (and charging!) when the caller gives up.
                await Task.Delay(5_000, ct);
                break;

            default:
                await Task.Delay(latencyMs, ct);
                break;
        }

        // Issuer decisions are business outcomes, NOT technical failures.
        return request.CardToken switch
        {
            "tok_insufficient_funds" => new(AuthorizationStatus.Declined, Name, null, "51 Insufficient funds"),
            "tok_stolen_card" => new(AuthorizationStatus.Declined, Name, null, "43 Stolen card"),
            _ => new(AuthorizationStatus.Approved, Name, Random.Shared.Next(100000, 999999).ToString(), null)
        };
    }
}

/// <summary>An HTTP-client-like wrapper for one acquirer: call timeout plus its own circuit breaker.</summary>
public sealed class AcquirerClient(SimulatedAcquirer acquirer, CircuitBreaker breaker, TimeSpan timeout)
{
    public string Name => acquirer.Name;
    public CircuitBreaker Breaker => breaker;

    public Task<AuthorizationResponse> AuthorizeAsync(PaymentRequest request) =>
        breaker.ExecuteAsync(async () =>
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                return await acquirer.AuthorizeAsync(request, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new AcquirerTimeoutException(acquirer.Name, timeout);
            }
        });
}

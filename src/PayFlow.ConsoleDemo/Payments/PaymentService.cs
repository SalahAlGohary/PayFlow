using System.Diagnostics;
using PayFlow.Resilience;

namespace PaymentsPoc.Payments;

public enum PaymentOutcome
{
    Approved,
    Declined,
    /// <summary>No acquirer could take it. Stored and retried later; the shopper sees "processing".</summary>
    Queued,
    /// <summary>An acquirer timed out: it may or may not have charged the card. Needs reconciliation.</summary>
    PendingReconciliation
}

public sealed record PaymentResult(
    PaymentRequest Request,
    PaymentOutcome Outcome,
    string? Acquirer,
    string Detail,
    IReadOnlyList<string> Route,
    TimeSpan Elapsed);

/// <summary>
/// Payment orchestration: try the primary acquirer, fail over to the secondary, and as a last resort
/// store the payment for later. Each acquirer has its OWN circuit breaker, so an outage at one
/// does not affect the other.
/// </summary>
public sealed class PaymentService(IReadOnlyList<AcquirerClient> acquirersByPriority)
{
    public List<PaymentRequest> RetryQueue { get; } = [];
    public List<PaymentRequest> ReconciliationQueue { get; } = [];

    public async Task<PaymentResult> AuthorizeAsync(PaymentRequest request)
    {
        var sw = Stopwatch.StartNew();
        var route = new List<string>();

        foreach (var acquirer in acquirersByPriority)
        {
            try
            {
                var response = await acquirer.AuthorizeAsync(request);
                return response.Status == AuthorizationStatus.Approved
                    ? new(request, PaymentOutcome.Approved, response.Acquirer, $"auth code {response.AuthCode}", route, sw.Elapsed)
                    : new(request, PaymentOutcome.Declined, response.Acquirer, response.DeclineReason!, route, sw.Elapsed);
            }
            catch (CircuitOpenException)
            {
                // Nothing was sent, so trying the next acquirer cannot double-charge.
                route.Add($"{acquirer.Name}: circuit OPEN, skipped instantly");
            }
            catch (AcquirerUnavailableException)
            {
                // Refused before processing. Safe to try the next acquirer.
                route.Add($"{acquirer.Name}: 503");
            }
            catch (AcquirerTimeoutException ex)
            {
                // The dangerous case: the card may have been charged. Retrying at another acquirer
                // could charge the shopper twice, so park it for reconciliation instead.
                route.Add($"{acquirer.Name}: TIMEOUT");
                ReconciliationQueue.Add(request);
                return new(request, PaymentOutcome.PendingReconciliation, acquirer.Name,
                    $"{ex.Message}; outcome unknown, NOT retried elsewhere", route, sw.Elapsed);
            }
        }

        RetryQueue.Add(request);
        return new(request, PaymentOutcome.Queued, null, "all acquirers unavailable, stored for retry", route, sw.Elapsed);
    }
}

using System.Diagnostics;
using PayFlow.Api.Acquirers;
using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;
using PayFlow.Resilience;

namespace PayFlow.Api.Payments;

public sealed class PaymentValidationException(IDictionary<string, string[]> errors) : Exception("Invalid payment request")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

public sealed class IdempotencyConflictException(string message) : Exception(message);

/// <summary>
/// Routes a payment through the acquirers in priority order.
///
///   circuit open / 503 / connection refused -> nothing was charged -> try the next acquirer
///   timeout / 5xx                            -> card MAY be charged -> stop, PendingReconciliation
///   all acquirers unavailable                -> Queued (store-and-forward), retried by RetryQueueWorker
/// </summary>
public sealed class PaymentOrchestrator(AcquirerRegistry registry, PaymentStore store, ILogger<PaymentOrchestrator> logger)
{
    public async Task<(Payment Payment, bool Replayed)> CreateAsync(CreatePaymentRequest request, string? clientReference)
    {
        Validate(request);

        var (payment, created) = store.Add(new Payment($"pay_{Guid.NewGuid():N}"[..20], clientReference, request));
        if (!created)
        {
            if (!payment.Matches(request))
                throw new IdempotencyConflictException("Idempotency-Key was already used for a different payment.");
            return (payment, true);
        }

        // Deliberately NOT using the HTTP request's cancellation token: if the shopper's browser disconnects
        // mid-authorization we must still finish the call, otherwise we'd create an "unknown outcome" ourselves.
        payment.TryBeginProcessing();
        try
        {
            await RouteAsync(payment);
        }
        finally
        {
            payment.EndProcessing();
        }
        return (payment, false);
    }

    /// <summary>Called by the retry worker for Queued payments.</summary>
    public async Task<bool> RetryAsync(Payment payment)
    {
        if (payment.Status != PaymentStatus.Queued || !payment.TryBeginProcessing()) return false;
        try
        {
            payment.IncrementRetry();
            await RouteAsync(payment);
            return true;
        }
        finally
        {
            payment.EndProcessing();
        }
    }

    /// <summary>Called by the reconciliation worker: ask the acquirer that timed out what really happened.</summary>
    public async Task ReconcileAsync(Payment payment)
    {
        if (payment.Status != PaymentStatus.PendingReconciliation || !payment.TryBeginProcessing()) return;
        try
        {
            var client = payment.UncertainAt is { } name ? registry.Find(name) : null;
            if (client is null)
            {
                payment.MarkFailed("reconciliation impossible: acquirer no longer configured, escalate to operations");
                return;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var found = await client.LookupAsync(payment.Id);
                if (found is not null)
                {
                    payment.AddAttempt(client.Name, $"reconciliation: acquirer HAD processed it ({found.Status})", sw.Elapsed);
                    payment.MarkAuthorized(found, "resolved by reconciliation: the timed-out call had gone through");
                    logger.LogInformation("Reconciled {PaymentId}: {Status} at {Acquirer}", payment.Id, found.Status, client.Name);
                }
                else
                {
                    payment.AddAttempt(client.Name, "reconciliation: acquirer has no record", sw.Elapsed);
                    payment.MarkQueued("reconciliation: never processed, safe to retry");
                    logger.LogInformation("Reconciled {PaymentId}: never processed at {Acquirer}, re-queued", payment.Id, client.Name);
                }
            }
            catch (Exception ex) when (ex is CircuitOpenException || AcquirerClient.IsDependencyFailure(ex))
            {
                // Acquirer still unhealthy. Stay pending and ask again later.
                logger.LogDebug("Reconciliation of {PaymentId} postponed: {Reason}", payment.Id, ex.Message);
            }
        }
        finally
        {
            payment.EndProcessing();
        }
    }

    private async Task RouteAsync(Payment payment)
    {
        var request = new AuthorizeRequest(payment.Merchant, payment.Amount, payment.Currency, payment.CardToken);

        foreach (var acquirer in registry.ByPriority)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var response = await acquirer.AuthorizeAsync(payment.Id, request);
                payment.AddAttempt(acquirer.Name,
                    response.Status == AuthorizationStatus.Approved ? "approved" : $"declined {response.DeclineCode} {response.DeclineReason}",
                    sw.Elapsed);
                payment.MarkAuthorized(response, payment.RetryCount > 0 ? $"processed on retry #{payment.RetryCount}" : null);
                return;
            }
            catch (CircuitOpenException ex)
            {
                payment.AddAttempt(acquirer.Name, $"skipped: circuit {ex.State}", sw.Elapsed);
            }
            catch (AcquirerUnavailableException ex)
            {
                payment.AddAttempt(acquirer.Name, $"unavailable: {ex.Message}", sw.Elapsed);
            }
            catch (AcquirerOutcomeUnknownException ex)
            {
                payment.AddAttempt(acquirer.Name, $"OUTCOME UNKNOWN: {ex.Message}", sw.Elapsed);
                payment.MarkPendingReconciliation(acquirer.Name,
                    "acquirer did not answer in time; the card may have been charged. Not sent to another acquirer (double-charge risk)");
                logger.LogWarning("Payment {PaymentId} outcome unknown at {Acquirer}: {Reason}", payment.Id, acquirer.Name, ex.Message);
                return;
            }
            catch (AcquirerRejectedException ex)
            {
                payment.AddAttempt(acquirer.Name, $"rejected: {ex.Message}", sw.Elapsed);
                payment.MarkFailed($"acquirer rejected the request ({ex.StatusCode})");
                return;
            }
        }

        payment.MarkQueued("no acquirer available; stored and will be retried automatically");
    }

    private static void Validate(CreatePaymentRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(r.Merchant)) errors["merchant"] = ["Merchant is required."];
        if (r.Amount <= 0) errors["amount"] = ["Amount must be greater than zero."];
        if (decimal.Round(r.Amount, 2) != r.Amount) errors["amount"] = ["Amount can have at most 2 decimals."];
        if (r.Currency is not { Length: 3 } || !r.Currency.All(char.IsLetter)) errors["currency"] = ["Currency must be a 3-letter ISO code."];
        if (string.IsNullOrWhiteSpace(r.CardToken)) errors["cardToken"] = ["Card token is required."];
        if (errors.Count > 0) throw new PaymentValidationException(errors);
    }
}

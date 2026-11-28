using Microsoft.Extensions.Options;
using PayFlow.Api.Options;
using PayFlow.Api.Payments;
using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Workers;

/// <summary>
/// Resolves "outcome unknown" payments by asking the acquirer that timed out (GET /v1/authorizations/{key}):
///   found     -> it DID charge: mark Approved/Declined (never charge again elsewhere)
///   not found -> it never processed it: safe to re-queue
///   still down -> try again next pass
/// In production this is complemented by matching against the acquirer's daily settlement files.
/// </summary>
public sealed class ReconciliationWorker(
    PaymentStore store,
    PaymentOrchestrator orchestrator,
    IOptions<PayFlowOptions> options,
    ILogger<ReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.Workers;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.ReconciliationIntervalSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var payment in store.WithStatus(PaymentStatus.PendingReconciliation))
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    if ((DateTimeOffset.UtcNow - payment.UpdatedAt).TotalSeconds < settings.ReconciliationGraceSeconds) continue;
                    await orchestrator.ReconcileAsync(payment);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Reconciliation pass failed");
            }
        }
    }
}

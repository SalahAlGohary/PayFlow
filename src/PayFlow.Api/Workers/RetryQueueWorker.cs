using Microsoft.Extensions.Options;
using PayFlow.Api.Acquirers;
using PayFlow.Api.Options;
using PayFlow.Api.Payments;
using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Workers;

/// <summary>
/// Store-and-forward: periodically re-sends Queued payments. It checks the circuit breakers first,
/// so while every acquirer is down it does nothing instead of hammering them.
/// </summary>
public sealed class RetryQueueWorker(
    PaymentStore store,
    PaymentOrchestrator orchestrator,
    AcquirerRegistry registry,
    IOptions<PayFlowOptions> options,
    ILogger<RetryQueueWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.Workers;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.RetryIntervalSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var payment in store.WithStatus(PaymentStatus.Queued))
                {
                    if (stoppingToken.IsCancellationRequested) return;

                    var age = DateTimeOffset.UtcNow - payment.CreatedAt;
                    if (payment.RetryCount >= settings.MaxRetryAttempts || age.TotalSeconds > settings.MaxQueueAgeSeconds)
                    {
                        payment.MarkFailed($"gave up after {payment.RetryCount} retries / {age.TotalSeconds:0}s; ask the shopper to pay again");
                        continue;
                    }

                    // Every circuit open: don't even try. This is the breaker protecting the acquirers' recovery.
                    if (!registry.AnyCallPermitted) break;

                    await orchestrator.RetryAsync(payment);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Retry queue pass failed");
            }
        }
    }
}

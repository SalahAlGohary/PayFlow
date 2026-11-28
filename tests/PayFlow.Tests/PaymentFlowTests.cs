using System.Net;
using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;

namespace PayFlow.Tests;

/// <summary>End-to-end: real HTTP pipeline, real simulators, real breakers and workers, all in memory.</summary>
public class PaymentFlowTests
{
    [Fact]
    public async Task Healthy_payment_is_approved_by_the_primary_acquirer()
    {
        await using var host = new PayFlowHost();

        var (response, payment) = await host.PayAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(PaymentStatus.Approved, payment.Status);
        Assert.Equal("Primary", payment.Acquirer);
        Assert.NotNull(payment.AuthCode);
    }

    [Fact]
    public async Task Card_declines_are_business_outcomes_and_never_trip_the_breaker()
    {
        await using var host = new PayFlowHost();

        for (var i = 0; i < 8; i++)
        {
            var (_, payment) = await host.PayAsync("tok_insufficient_funds");
            Assert.Equal(PaymentStatus.Declined, payment.Status);
            Assert.Equal("51", payment.DeclineCode);
        }

        Assert.Equal("Closed", (await host.CircuitAsync("Primary")).State);
    }

    [Fact]
    public async Task Primary_outage_trips_its_breaker_and_payments_fail_over_instantly()
    {
        await using var host = new PayFlowHost();
        await host.SetModeAsync("Primary", SimulatorMode.Down);

        var payments = new List<PaymentView>();
        for (var i = 0; i < 6; i++) payments.Add((await host.PayAsync()).Payment);

        Assert.All(payments, p => Assert.Equal("Secondary", p.Acquirer));
        Assert.All(payments, p => Assert.Equal(PaymentStatus.Approved, p.Status));

        // First 4 calls reached the sick Primary (that's how the breaker learned); the rest were never sent.
        Assert.All(payments.Take(4), p => Assert.StartsWith("unavailable", p.Attempts[0].Result));
        Assert.All(payments.Skip(4), p => Assert.Equal("skipped: circuit Open", p.Attempts[0].Result));
        Assert.Equal(4, (await host.SimulatorStatsAsync("Primary")).Received);
        Assert.Equal("Open", (await host.CircuitAsync("Primary")).State);
    }

    [Fact]
    public async Task After_the_break_a_successful_trial_call_closes_the_circuit()
    {
        await using var host = new PayFlowHost();
        await host.SetModeAsync("Primary", SimulatorMode.Down);
        for (var i = 0; i < 4; i++) await host.PayAsync();
        Assert.Equal("Open", (await host.CircuitAsync("Primary")).State);

        await host.SetModeAsync("Primary", SimulatorMode.Healthy);
        await Task.Delay(1200); // break duration = 1 s

        var (_, payment) = await host.PayAsync();
        Assert.Equal("Primary", payment.Acquirer);
        Assert.Equal("Closed", (await host.CircuitAsync("Primary")).State);

        var transitions = (await host.EventsAsync()).Select(e => $"{e.From}->{e.To}").Reverse().ToList();
        Assert.Equal(["Closed->Open", "Open->HalfOpen", "HalfOpen->Closed"], transitions);
    }

    [Fact]
    public async Task Total_outage_queues_payments_and_the_retry_worker_completes_them_after_recovery()
    {
        await using var host = new PayFlowHost();
        await host.SetModeAsync("Primary", SimulatorMode.Down);
        await host.SetModeAsync("Secondary", SimulatorMode.Down);

        var queued = new List<PaymentView>();
        for (var i = 0; i < 5; i++)
        {
            var (response, payment) = await host.PayAsync();
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(PaymentStatus.Queued, payment.Status);
            queued.Add(payment);
        }
        Assert.Equal("Open", (await host.CircuitAsync("Secondary")).State);

        await host.SetModeAsync("Primary", SimulatorMode.Healthy);
        await host.SetModeAsync("Secondary", SimulatorMode.Healthy);

        foreach (var p in queued)
        {
            await PayFlowHost.EventuallyAsync(
                async () => (await host.GetPaymentAsync(p.Id)).Status == PaymentStatus.Approved,
                $"{p.Id} is approved by the retry worker");
            Assert.True((await host.GetPaymentAsync(p.Id)).RetryCount > 0);
        }
    }

    [Fact]
    public async Task Timeout_is_never_failed_over_and_reconciliation_finds_the_real_outcome()
    {
        await using var host = new PayFlowHost();
        await host.SetModeAsync("Primary", SimulatorMode.Slow); // charges the card, answers after 3 s; we time out at 300 ms

        var (response, payment) = await host.PayAsync();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(PaymentStatus.PendingReconciliation, payment.Status);
        Assert.Single(payment.Attempts);                              // NOT sent to Secondary
        Assert.Equal(0, (await host.SimulatorStatsAsync("Secondary")).Received);

        await PayFlowHost.EventuallyAsync(
            async () => (await host.GetPaymentAsync(payment.Id)).Status == PaymentStatus.Approved,
            "reconciliation confirms the timed-out authorization");

        var resolved = await host.GetPaymentAsync(payment.Id);
        Assert.Equal("Primary", resolved.Acquirer);
        Assert.Contains("reconciliation", resolved.StatusDetail);
        Assert.Equal(1, (await host.SimulatorStatsAsync("Primary")).StoredAuthorizations); // charged exactly once
    }

    [Fact]
    public async Task Same_idempotency_key_returns_the_same_payment_and_rejects_a_different_amount()
    {
        await using var host = new PayFlowHost();

        var (_, first) = await host.PayAsync(idempotencyKey: "order-123");
        var (replayResponse, replay) = await host.PayAsync(idempotencyKey: "order-123");
        var (conflict, _) = await host.PayAsync(amount: 99m, idempotencyKey: "order-123");

        Assert.Equal(first.Id, replay.Id);
        Assert.True(replayResponse.Headers.Contains(AcquirerHeaders.IdempotentReplayed));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(1, (await host.SimulatorStatsAsync("Primary")).Received);
    }

    [Fact]
    public async Task Invalid_request_returns_400()
    {
        await using var host = new PayFlowHost();
        var (response, _) = await host.PayAsync(amount: -5m);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Operator_can_isolate_an_acquirer()
    {
        await using var host = new PayFlowHost();
        (await host.Api.PostAsync("/api/circuits/Primary/isolate", null)).EnsureSuccessStatusCode();

        var (_, payment) = await host.PayAsync();

        Assert.Equal("Secondary", payment.Acquirer);
        Assert.Equal(0, (await host.SimulatorStatsAsync("Primary")).Received);
        Assert.Equal("Isolated", (await host.CircuitAsync("Primary")).State);
    }
}

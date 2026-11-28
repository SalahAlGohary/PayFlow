using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Payments;

/// <summary>A payment and its full routing history. Thread-safe: mutated by requests and background workers.</summary>
public sealed class Payment
{
    private readonly object _sync = new();
    private readonly List<PaymentAttemptView> _attempts = [];
    private int _processing;

    public Payment(string id, string? clientReference, CreatePaymentRequest request)
    {
        Id = id;
        ClientReference = clientReference;
        Merchant = request.Merchant.Trim();
        Amount = request.Amount;
        Currency = request.Currency.ToUpperInvariant();
        CardToken = request.CardToken;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Our payment id. Also the idempotency key sent to every acquirer.</summary>
    public string Id { get; }
    /// <summary>The merchant's own Idempotency-Key, if they sent one.</summary>
    public string? ClientReference { get; }
    public string Merchant { get; }
    public decimal Amount { get; }
    public string Currency { get; }
    public string CardToken { get; }
    public DateTimeOffset CreatedAt { get; }

    public PaymentStatus Status { get; private set; } = PaymentStatus.Processing;
    public string? Acquirer { get; private set; }
    public string? AuthCode { get; private set; }
    public string? DeclineCode { get; private set; }
    public string? DeclineReason { get; private set; }
    public string? StatusDetail { get; private set; }
    public int RetryCount { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Acquirer that timed out on this payment. Until reconciled, the payment must not go anywhere else.</summary>
    public string? UncertainAt { get; private set; }

    public bool TryBeginProcessing() => Interlocked.CompareExchange(ref _processing, 1, 0) == 0;
    public void EndProcessing() => Volatile.Write(ref _processing, 0);

    public bool Matches(CreatePaymentRequest other) =>
        Amount == other.Amount &&
        string.Equals(Currency, other.Currency, StringComparison.OrdinalIgnoreCase) &&
        CardToken == other.CardToken;

    public void AddAttempt(string acquirer, string result, TimeSpan elapsed)
    {
        lock (_sync) _attempts.Add(new PaymentAttemptView(DateTimeOffset.UtcNow, acquirer, result, Math.Round(elapsed.TotalMilliseconds, 1)));
    }

    public void IncrementRetry()
    {
        lock (_sync) RetryCount++;
    }

    public void MarkAuthorized(AuthorizeResponse response, string? detail = null) => Update(() =>
    {
        Status = response.Status == AuthorizationStatus.Approved ? PaymentStatus.Approved : PaymentStatus.Declined;
        Acquirer = response.Acquirer;
        AuthCode = response.AuthCode;
        DeclineCode = response.DeclineCode;
        DeclineReason = response.DeclineReason;
        UncertainAt = null;
        StatusDetail = detail;
    });

    public void MarkQueued(string detail) => Update(() =>
    {
        Status = PaymentStatus.Queued;
        UncertainAt = null;
        StatusDetail = detail;
    });

    public void MarkPendingReconciliation(string acquirer, string detail) => Update(() =>
    {
        Status = PaymentStatus.PendingReconciliation;
        Acquirer = acquirer;
        UncertainAt = acquirer;
        StatusDetail = detail;
    });

    public void MarkFailed(string detail) => Update(() =>
    {
        Status = PaymentStatus.Failed;
        StatusDetail = detail;
    });

    public PaymentView ToView()
    {
        lock (_sync)
        {
            return new PaymentView(Id, ClientReference, Merchant, Amount, Currency, CardToken, Status, Acquirer,
                AuthCode, DeclineCode, DeclineReason, StatusDetail, RetryCount, _attempts.ToList(), CreatedAt, UpdatedAt);
        }
    }

    private void Update(Action apply)
    {
        lock (_sync)
        {
            apply();
            UpdatedAt = DateTimeOffset.UtcNow;
        }
    }
}

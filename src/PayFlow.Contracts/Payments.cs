// Public contract of PayFlow.Api (used by the dashboard, the traffic simulator and the tests).
namespace PayFlow.Contracts.Payments;

public sealed record CreatePaymentRequest(string Merchant, decimal Amount, string Currency, string CardToken);

public enum PaymentStatus
{
    Processing,
    Approved,
    Declined,
    /// <summary>No acquirer could take it (all down / circuits open). Retried by the retry worker.</summary>
    Queued,
    /// <summary>An acquirer timed out: it may have charged the card. Resolved by the reconciliation worker.</summary>
    PendingReconciliation,
    /// <summary>Gave up (request rejected by the acquirer, or queued for too long).</summary>
    Failed
}

public sealed record PaymentAttemptView(DateTimeOffset At, string Acquirer, string Result, double ElapsedMs);

public sealed record PaymentView(
    string Id,
    string? ClientReference,
    string Merchant,
    decimal Amount,
    string Currency,
    string CardToken,
    PaymentStatus Status,
    string? Acquirer,
    string? AuthCode,
    string? DeclineCode,
    string? DeclineReason,
    string? StatusDetail,
    int RetryCount,
    IReadOnlyList<PaymentAttemptView> Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CircuitView(
    string Name,
    int Priority,
    string State,
    int CallsInWindow,
    int FailuresInWindow,
    double FailureRate,
    double? RetryAfterSeconds,
    long TotalCalls,
    long TotalFailures,
    long RejectedCalls,
    string? LastReason,
    CircuitSettingsView Settings);

public sealed record CircuitSettingsView(
    int SamplingWindowSize,
    double FailureRateThreshold,
    int MinimumThroughput,
    double BreakDurationSeconds,
    int HalfOpenPermittedCalls,
    double TimeoutMs);

public sealed record CircuitEventView(DateTimeOffset At, string Circuit, string From, string To, string Reason);

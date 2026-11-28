using System.Text.Json;
using System.Text.Json.Serialization;

// Wire contract between PayFlow.Api and an acquirer (implemented here by PayFlow.AcquirerSimulator).
namespace PayFlow.Contracts.Acquirer;

public static class AcquirerHeaders
{
    /// <summary>Required on every authorization. Same key = same payment; the acquirer must never charge twice.</summary>
    public const string IdempotencyKey = "Idempotency-Key";

    /// <summary>Set by the acquirer when it returns a stored result for a repeated key.</summary>
    public const string IdempotentReplayed = "Idempotent-Replayed";
}

public sealed record AuthorizeRequest(string Merchant, decimal Amount, string Currency, string CardToken);

public enum AuthorizationStatus { Approved, Declined }

public sealed record AuthorizeResponse(
    string IdempotencyKey,
    string Acquirer,
    AuthorizationStatus Status,
    string? AuthCode,
    string? DeclineCode,
    string? DeclineReason,
    DateTimeOffset ProcessedAt);

public enum SimulatorMode
{
    /// <summary>Normal latency, normal answers.</summary>
    Healthy,
    /// <summary>Overloaded: processes (charges!) the payment but answers after SlowDelayMs. Callers time out.</summary>
    Slow,
    /// <summary>Refuses everything with HTTP 503 before processing.</summary>
    Down,
    /// <summary>Refuses FlakyFailureRate of requests with HTTP 503.</summary>
    Flaky
}

public sealed record SimulatorSettings(SimulatorMode Mode, int LatencyMs, int SlowDelayMs, double FlakyFailureRate);

/// <summary>Partial update: null fields are left unchanged.</summary>
public sealed record SimulatorSettingsUpdate(SimulatorMode? Mode, int? LatencyMs, int? SlowDelayMs, double? FlakyFailureRate);

public sealed record SimulatorStats(
    string Acquirer,
    SimulatorSettings Settings,
    long Received,
    long Approved,
    long Declined,
    long Rejected503,
    long IdempotentReplays,
    long SlowResponses,
    long Lookups,
    int StoredAuthorizations);

public static class ContractJson
{
    /// <summary>Shared serializer settings: camelCase + enums as strings.</summary>
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

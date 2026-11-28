using Microsoft.Extensions.Options;
using PayFlow.Api.Observability;
using PayFlow.Api.Options;
using PayFlow.Contracts.Payments;
using PayFlow.Resilience;

namespace PayFlow.Api.Acquirers;

/// <summary>Builds one AcquirerClient + one CircuitBreaker per configured acquirer, ordered by priority.</summary>
public sealed class AcquirerRegistry
{
    public AcquirerRegistry(
        IOptions<PayFlowOptions> options,
        IHttpClientFactory httpFactory,
        CircuitEventLog events,
        TimeProvider clock,
        ILogger<AcquirerRegistry> logger)
    {
        var o = options.Value;
        if (o.Acquirers.Count == 0)
            throw new InvalidOperationException("No acquirers configured under PayFlow:Acquirers.");

        ByPriority = o.Acquirers
            .OrderBy(a => a.Priority)
            .Select(a =>
            {
                var breaker = new CircuitBreaker(new CircuitBreakerOptions
                {
                    Name = a.Name,
                    Enabled = o.CircuitBreakersEnabled,
                    SamplingWindowSize = o.CircuitBreaker.SamplingWindowSize,
                    FailureRateThreshold = o.CircuitBreaker.FailureRateThreshold,
                    MinimumThroughput = o.CircuitBreaker.MinimumThroughput,
                    BreakDuration = TimeSpan.FromSeconds(o.CircuitBreaker.BreakDurationSeconds),
                    HalfOpenPermittedCalls = o.CircuitBreaker.HalfOpenPermittedCalls,
                    ShouldCountAsFailure = AcquirerClient.IsDependencyFailure
                }, clock);

                breaker.StateChanged += (b, from, to, reason) =>
                {
                    events.Add(new CircuitEventView(clock.GetUtcNow(), b.Name, from.ToString(), to.ToString(), reason));
                    logger.Log(to == CircuitState.Closed ? LogLevel.Information : LogLevel.Warning,
                        "Circuit {Circuit}: {From} -> {To} ({Reason})", b.Name, from, to, reason);
                };

                return new AcquirerClient(a, breaker, httpFactory);
            })
            .ToList();

        BreakersEnabled = o.CircuitBreakersEnabled;
    }

    public IReadOnlyList<AcquirerClient> ByPriority { get; }
    public bool BreakersEnabled { get; }

    public AcquirerClient? Find(string name) =>
        ByPriority.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>True if at least one acquirer would accept a call right now.</summary>
    public bool AnyCallPermitted => ByPriority.Any(c => c.Breaker.IsCallPermitted);

    public IReadOnlyList<CircuitView> Circuits() => ByPriority.Select(ToView).ToList();

    public static CircuitView ToView(AcquirerClient client)
    {
        var s = client.Breaker.Snapshot();
        var o = client.Breaker.Options;
        return new CircuitView(
            s.Name, client.Priority,
            o.Enabled ? s.State.ToString() : "Disabled",
            s.CallsInWindow, s.FailuresInWindow, Math.Round(s.FailureRate, 3),
            s.RetryAfter is { } r && r != TimeSpan.MaxValue ? Math.Round(r.TotalSeconds, 1) : null,
            s.TotalCalls, s.TotalFailures, s.RejectedCalls, s.LastReason,
            new CircuitSettingsView(o.SamplingWindowSize, o.FailureRateThreshold, o.MinimumThroughput,
                o.BreakDuration.TotalSeconds, o.HalfOpenPermittedCalls, client.Timeout.TotalMilliseconds));
    }
}

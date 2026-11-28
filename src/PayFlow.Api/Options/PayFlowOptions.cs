namespace PayFlow.Api.Options;

public sealed class PayFlowOptions
{
    public const string Section = "PayFlow";

    /// <summary>Set to false to run the same system without circuit breakers (for comparison).</summary>
    public bool CircuitBreakersEnabled { get; set; } = true;

    public List<AcquirerEndpointOptions> Acquirers { get; set; } = [];
    public BreakerSettings CircuitBreaker { get; set; } = new();
    public WorkerSettings Workers { get; set; } = new();
}

public sealed class AcquirerEndpointOptions
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    /// <summary>Lower = tried first.</summary>
    public int Priority { get; set; } = 1;
    public int TimeoutMs { get; set; } = 800;
}

public sealed class BreakerSettings
{
    public int SamplingWindowSize { get; set; } = 10;
    public double FailureRateThreshold { get; set; } = 0.5;
    public int MinimumThroughput { get; set; } = 5;
    public double BreakDurationSeconds { get; set; } = 10;
    public int HalfOpenPermittedCalls { get; set; } = 1;
}

public sealed class WorkerSettings
{
    public double RetryIntervalSeconds { get; set; } = 2;
    public double ReconciliationIntervalSeconds { get; set; } = 3;
    /// <summary>Wait this long after a timeout before asking the acquirer what happened (lets in-flight work land).</summary>
    public double ReconciliationGraceSeconds { get; set; } = 2;
    public int MaxRetryAttempts { get; set; } = 30;
    public double MaxQueueAgeSeconds { get; set; } = 600;
}

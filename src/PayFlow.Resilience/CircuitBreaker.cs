namespace PayFlow.Resilience;

public enum CircuitState
{
    /// <summary>Normal: calls flow through and outcomes are recorded.</summary>
    Closed,
    /// <summary>Tripped: calls are rejected instantly until the break duration elapses.</summary>
    Open,
    /// <summary>Probing: a limited number of trial calls decide whether to close or re-open.</summary>
    HalfOpen,
    /// <summary>Manually forced open by an operator (e.g. planned acquirer maintenance). Only Reset() closes it.</summary>
    Isolated
}

public sealed record CircuitBreakerOptions
{
    public required string Name { get; init; }

    /// <summary>How many of the most recent calls are used to compute the failure rate.</summary>
    public int SamplingWindowSize { get; init; } = 10;

    /// <summary>Trip when this share of calls in the window failed (0.5 = 50%).</summary>
    public double FailureRateThreshold { get; init; } = 0.5;

    /// <summary>Don't judge the dependency until the window holds at least this many calls.</summary>
    public int MinimumThroughput { get; init; } = 5;

    /// <summary>How long the breaker stays OPEN (failing fast) before letting a trial call through.</summary>
    public TimeSpan BreakDuration { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Trial calls allowed while HALF-OPEN. All of them must succeed to close again.</summary>
    public int HalfOpenPermittedCalls { get; init; } = 1;

    /// <summary>
    /// Which exceptions mean "the dependency is unhealthy". In payments this is crucial:
    /// a card DECLINE or a 400 validation error is not an outage; a 503 or a timeout is.
    /// </summary>
    public Func<Exception, bool> ShouldCountAsFailure { get; init; } = _ => true;

    /// <summary>Lets demos switch the breaker off entirely to compare behaviour.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>Thrown instead of calling the dependency. Nothing was sent, so failing over is always safe.</summary>
public sealed class CircuitOpenException(string circuitName, CircuitState state, TimeSpan retryAfter, string reason)
    : Exception($"Circuit '{circuitName}' is {state} ({reason}); call rejected without contacting the dependency")
{
    public string CircuitName { get; } = circuitName;
    public CircuitState State { get; } = state;
    public TimeSpan RetryAfter { get; } = retryAfter;
}

public sealed record CircuitSnapshot(
    string Name,
    CircuitState State,
    int CallsInWindow,
    int FailuresInWindow,
    double FailureRate,
    DateTimeOffset? OpenedAt,
    TimeSpan? RetryAfter,
    long TotalCalls,
    long TotalFailures,
    long RejectedCalls,
    string? LastReason);

/// <summary>
/// A thread-safe, count-based circuit breaker (same model as Resilience4j / Polly v8).
///
///   CLOSED    -- failure rate >= threshold -->  OPEN
///   OPEN      -- break duration elapsed    -->  HALF-OPEN (let trial calls through)
///   HALF-OPEN -- trial calls succeed       -->  CLOSED
///   HALF-OPEN -- a trial call fails        -->  OPEN (start a new break)
///   any       -- Isolate()                 -->  ISOLATED, Reset() --> CLOSED
/// </summary>
public sealed class CircuitBreaker
{
    private readonly CircuitBreakerOptions _options;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    // Sliding window of the most recent outcomes: true = failure.
    private readonly Queue<bool> _window = new();
    private int _failuresInWindow;

    private CircuitState _state = CircuitState.Closed;
    private DateTimeOffset? _openedAt;
    private int _halfOpenInFlight;
    private int _halfOpenSuccesses;
    private long _totalCalls;
    private long _totalFailures;
    private long _rejectedCalls;
    private string? _lastReason;

    // State-change notifications are raised outside the lock so handlers can't deadlock us.
    private readonly List<(CircuitState From, CircuitState To, string Reason)> _pendingEvents = [];

    public event Action<CircuitBreaker, CircuitState, CircuitState, string>? StateChanged;

    public CircuitBreaker(CircuitBreakerOptions options, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SamplingWindowSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MinimumThroughput, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.HalfOpenPermittedCalls, 1);
        if (options.FailureRateThreshold is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(options), "FailureRateThreshold must be in (0, 1].");

        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    public string Name => _options.Name;
    public CircuitBreakerOptions Options => _options;

    public CircuitState State
    {
        get { lock (_gate) return _state; }
    }

    /// <summary>Would a call be let through right now? Read-only peek, used by background workers to avoid churn.</summary>
    public bool IsCallPermitted
    {
        get
        {
            if (!_options.Enabled) return true;
            lock (_gate)
            {
                return _state switch
                {
                    CircuitState.Closed => true,
                    CircuitState.Open => _clock.GetUtcNow() - _openedAt >= _options.BreakDuration,
                    CircuitState.HalfOpen => _halfOpenInFlight < _options.HalfOpenPermittedCalls,
                    _ => false
                };
            }
        }
    }

    public async Task<T> ExecuteAsync<T>(Func<Task<T>> operation)
    {
        if (!_options.Enabled)
            return await operation();

        AcquirePermission(); // throws CircuitOpenException when we must fail fast

        try
        {
            var result = await operation();
            OnSuccess();
            return result;
        }
        catch (Exception ex) when (_options.ShouldCountAsFailure(ex))
        {
            OnFailure(ex);
            throw;
        }
        catch
        {
            OnIgnored(); // says nothing about the dependency's health
            throw;
        }
    }

    public CircuitSnapshot Snapshot()
    {
        lock (_gate)
        {
            TimeSpan? retryAfter = null;
            if (_state == CircuitState.Open && _openedAt is { } openedAt)
            {
                var remaining = _options.BreakDuration - (_clock.GetUtcNow() - openedAt);
                retryAfter = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }

            return new CircuitSnapshot(
                Name, _state, _window.Count, _failuresInWindow,
                _window.Count == 0 ? 0 : (double)_failuresInWindow / _window.Count,
                _state is CircuitState.Open or CircuitState.HalfOpen or CircuitState.Isolated ? _openedAt : null,
                retryAfter, _totalCalls, _totalFailures, _rejectedCalls, _lastReason);
        }
    }

    /// <summary>Operator override: stop all traffic to this dependency (planned maintenance, suspected fraud...).</summary>
    public void Isolate(string reason = "manually isolated by operator")
    {
        lock (_gate)
        {
            if (_state == CircuitState.Isolated) return;
            _openedAt = _clock.GetUtcNow();
            TransitionTo(CircuitState.Isolated, reason);
        }
        RaisePendingEvents();
    }

    /// <summary>Operator override: close the circuit and forget the recorded history.</summary>
    public void Reset(string reason = "manually reset by operator")
    {
        lock (_gate)
        {
            ResetWindow();
            _halfOpenInFlight = 0;
            _halfOpenSuccesses = 0;
            _openedAt = null;
            if (_state != CircuitState.Closed)
                TransitionTo(CircuitState.Closed, reason);
        }
        RaisePendingEvents();
    }

    private void AcquirePermission()
    {
        try
        {
            lock (_gate)
            {
                switch (_state)
                {
                    case CircuitState.Closed:
                        _totalCalls++;
                        return;

                    case CircuitState.Isolated:
                        _rejectedCalls++;
                        throw new CircuitOpenException(Name, _state, TimeSpan.MaxValue, _lastReason ?? "isolated");

                    case CircuitState.Open:
                        var elapsed = _clock.GetUtcNow() - _openedAt!.Value;
                        if (elapsed < _options.BreakDuration)
                        {
                            _rejectedCalls++;
                            throw new CircuitOpenException(Name, _state, _options.BreakDuration - elapsed, "cooling down");
                        }
                        _halfOpenInFlight = 0;
                        _halfOpenSuccesses = 0;
                        TransitionTo(CircuitState.HalfOpen,
                            $"break of {_options.BreakDuration.TotalSeconds:0.#}s elapsed, letting {_options.HalfOpenPermittedCalls} trial call(s) through");
                        goto case CircuitState.HalfOpen;

                    case CircuitState.HalfOpen:
                        if (_halfOpenInFlight >= _options.HalfOpenPermittedCalls)
                        {
                            _rejectedCalls++;
                            throw new CircuitOpenException(Name, _state, TimeSpan.Zero, "trial call already in progress");
                        }
                        _halfOpenInFlight++;
                        _totalCalls++;
                        return;
                }
            }
        }
        finally
        {
            RaisePendingEvents();
        }
    }

    private void OnSuccess()
    {
        lock (_gate)
        {
            if (_state == CircuitState.HalfOpen)
            {
                _halfOpenInFlight--;
                _halfOpenSuccesses++;
                if (_halfOpenSuccesses >= _options.HalfOpenPermittedCalls)
                {
                    ResetWindow();
                    _openedAt = null;
                    TransitionTo(CircuitState.Closed, "trial call(s) succeeded, dependency has recovered");
                }
            }
            else if (_state == CircuitState.Closed)
            {
                Record(failure: false);
            }
            // OPEN / ISOLATED: a slow call that started before we tripped. Ignore it.
        }
        RaisePendingEvents();
    }

    private void OnFailure(Exception ex)
    {
        lock (_gate)
        {
            _totalFailures++;
            if (_state == CircuitState.HalfOpen)
            {
                _halfOpenInFlight--;
                Trip($"trial call failed: {ex.Message}");
            }
            else if (_state == CircuitState.Closed)
            {
                Record(failure: true);
                var calls = _window.Count;
                var rate = (double)_failuresInWindow / calls;
                if (calls >= _options.MinimumThroughput && rate >= _options.FailureRateThreshold)
                    Trip($"{_failuresInWindow} of the last {calls} calls failed ({rate:P0} >= {_options.FailureRateThreshold:P0}); last error: {ex.Message}");
            }
        }
        RaisePendingEvents();
    }

    private void OnIgnored()
    {
        lock (_gate)
        {
            if (_state == CircuitState.HalfOpen)
                _halfOpenInFlight--; // free the trial slot; no verdict reached
        }
    }

    private void Trip(string reason)
    {
        _openedAt = _clock.GetUtcNow();
        TransitionTo(CircuitState.Open, reason);
    }

    private void Record(bool failure)
    {
        _window.Enqueue(failure);
        if (failure) _failuresInWindow++;
        while (_window.Count > _options.SamplingWindowSize)
        {
            if (_window.Dequeue()) _failuresInWindow--;
        }
    }

    private void ResetWindow()
    {
        _window.Clear();
        _failuresInWindow = 0;
    }

    private void TransitionTo(CircuitState next, string reason)
    {
        var previous = _state;
        _state = next;
        _lastReason = reason;
        _pendingEvents.Add((previous, next, reason));
    }

    private void RaisePendingEvents()
    {
        List<(CircuitState, CircuitState, string)> events;
        lock (_gate)
        {
            if (_pendingEvents.Count == 0) return;
            events = [.. _pendingEvents];
            _pendingEvents.Clear();
        }
        foreach (var (from, to, reason) in events)
            StateChanged?.Invoke(this, from, to, reason);
    }
}

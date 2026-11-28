using PayFlow.Resilience;

namespace PayFlow.Tests;

public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public sealed class OutageException() : Exception("503");
public sealed class BusinessException() : Exception("declined");

public class CircuitBreakerTests
{
    private readonly ManualClock _clock = new();

    private CircuitBreaker Create(int window = 4, int min = 4, double threshold = 0.5, int halfOpenCalls = 1) =>
        new(new CircuitBreakerOptions
        {
            Name = "test",
            SamplingWindowSize = window,
            MinimumThroughput = min,
            FailureRateThreshold = threshold,
            BreakDuration = TimeSpan.FromSeconds(10),
            HalfOpenPermittedCalls = halfOpenCalls,
            ShouldCountAsFailure = ex => ex is OutageException
        }, _clock);

    private static Task<int> Ok() => Task.FromResult(1);
    private static Task<int> Outage() => Task.FromException<int>(new OutageException());

    private static async Task Fail(CircuitBreaker b, int times = 1)
    {
        for (var i = 0; i < times; i++)
            await Assert.ThrowsAsync<OutageException>(() => b.ExecuteAsync(Outage));
    }

    [Fact]
    public async Task Stays_closed_until_minimum_throughput_is_reached()
    {
        var b = Create(window: 10, min: 4);
        await Fail(b, 3);
        Assert.Equal(CircuitState.Closed, b.State); // 3/3 failed, but too few calls to judge
        await Fail(b);
        Assert.Equal(CircuitState.Open, b.State);
    }

    [Fact]
    public async Task Opens_when_failure_rate_reaches_threshold()
    {
        var b = Create();
        await b.ExecuteAsync(Ok);
        await b.ExecuteAsync(Ok);
        await Fail(b);
        Assert.Equal(CircuitState.Closed, b.State); // 1/3
        await Fail(b);
        Assert.Equal(CircuitState.Open, b.State);   // 2/4 = 50%
    }

    [Fact]
    public async Task Old_outcomes_slide_out_of_the_window()
    {
        var b = Create(window: 4, min: 4, threshold: 0.75);
        await Fail(b, 2);
        for (var i = 0; i < 4; i++) await b.ExecuteAsync(Ok); // pushes both failures out
        await Fail(b, 2);
        Assert.Equal(CircuitState.Closed, b.State); // window = ok, ok, fail, fail = 50% < 75%
        Assert.Equal(2, b.Snapshot().FailuresInWindow);
    }

    [Fact]
    public async Task Open_circuit_rejects_without_calling_the_dependency()
    {
        var b = Create();
        await Fail(b, 4);
        var called = false;
        var ex = await Assert.ThrowsAsync<CircuitOpenException>(() => b.ExecuteAsync(() => { called = true; return Ok(); }));
        Assert.False(called);
        Assert.Equal(TimeSpan.FromSeconds(10), ex.RetryAfter);
        Assert.Equal(1, b.Snapshot().RejectedCalls);
    }

    [Fact]
    public async Task Ignored_exceptions_do_not_count_as_failures()
    {
        var b = Create();
        for (var i = 0; i < 10; i++)
            await Assert.ThrowsAsync<BusinessException>(() => b.ExecuteAsync<int>(() => throw new BusinessException()));
        Assert.Equal(CircuitState.Closed, b.State);
        Assert.Equal(0, b.Snapshot().CallsInWindow);
    }

    [Fact]
    public async Task After_break_duration_a_successful_trial_closes_the_circuit()
    {
        var b = Create();
        await Fail(b, 4);
        _clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(b.IsCallPermitted);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(b.IsCallPermitted);

        var transitions = new List<CircuitState>();
        b.StateChanged += (_, _, to, _) => transitions.Add(to);
        await b.ExecuteAsync(Ok);

        Assert.Equal([CircuitState.HalfOpen, CircuitState.Closed], transitions);
        Assert.Equal(0, b.Snapshot().CallsInWindow); // history reset on close
    }

    [Fact]
    public async Task Failed_trial_reopens_for_a_new_break()
    {
        var b = Create();
        await Fail(b, 4);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await Fail(b);
        Assert.Equal(CircuitState.Open, b.State);

        _clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<CircuitOpenException>(() => b.ExecuteAsync(Ok)); // new 10 s break started
    }

    [Fact]
    public async Task Half_open_allows_only_the_permitted_number_of_trial_calls()
    {
        var b = Create(halfOpenCalls: 1);
        await Fail(b, 4);
        _clock.Advance(TimeSpan.FromSeconds(10));

        var gate = new TaskCompletionSource<int>();
        var trial = b.ExecuteAsync(() => gate.Task);       // trial in flight
        var ex = await Assert.ThrowsAsync<CircuitOpenException>(() => b.ExecuteAsync(Ok));
        Assert.Equal(CircuitState.HalfOpen, ex.State);

        gate.SetResult(1);
        await trial;
        Assert.Equal(CircuitState.Closed, b.State);
    }

    [Fact]
    public async Task Multiple_trial_calls_must_all_succeed()
    {
        var b = Create(halfOpenCalls: 2);
        await Fail(b, 4);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await b.ExecuteAsync(Ok);
        Assert.Equal(CircuitState.HalfOpen, b.State);
        await b.ExecuteAsync(Ok);
        Assert.Equal(CircuitState.Closed, b.State);
    }

    [Fact]
    public async Task Isolate_blocks_everything_until_reset()
    {
        var b = Create();
        b.Isolate();
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.False(b.IsCallPermitted);
        await Assert.ThrowsAsync<CircuitOpenException>(() => b.ExecuteAsync(Ok));

        b.Reset();
        Assert.Equal(1, await b.ExecuteAsync(Ok));
    }

    [Fact]
    public async Task Disabled_breaker_always_calls_through()
    {
        var b = new CircuitBreaker(new CircuitBreakerOptions { Name = "off", Enabled = false, MinimumThroughput = 1 }, _clock);
        await Fail(b, 20);
        Assert.Equal(1, await b.ExecuteAsync(Ok));
    }

    [Fact]
    public async Task Is_thread_safe_under_concurrent_load()
    {
        var b = Create(window: 100, min: 50, threshold: 0.5);
        var tasks = Enumerable.Range(0, 1000).Select(i => Task.Run(async () =>
        {
            try { await b.ExecuteAsync(() => i % 2 == 0 ? Ok() : Outage()); }
            catch (OutageException) { }
            catch (CircuitOpenException) { }
        }));
        await Task.WhenAll(tasks);

        var s = b.Snapshot();
        Assert.Equal(1000, s.TotalCalls + s.RejectedCalls);
        Assert.InRange(s.CallsInWindow, 0, 100);
    }
}

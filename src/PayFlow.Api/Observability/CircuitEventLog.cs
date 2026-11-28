using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Observability;

/// <summary>In-memory ring buffer of circuit state transitions for the dashboard / API.</summary>
public sealed class CircuitEventLog(int capacity = 500)
{
    private readonly LinkedList<CircuitEventView> _events = new();
    private readonly object _gate = new();

    public CircuitEventLog() : this(500) { }

    public void Add(CircuitEventView e)
    {
        lock (_gate)
        {
            _events.AddFirst(e);
            while (_events.Count > capacity) _events.RemoveLast();
        }
    }

    public IReadOnlyList<CircuitEventView> Recent(int limit)
    {
        lock (_gate) return _events.Take(limit).ToList();
    }

    public void Clear()
    {
        lock (_gate) _events.Clear();
    }
}

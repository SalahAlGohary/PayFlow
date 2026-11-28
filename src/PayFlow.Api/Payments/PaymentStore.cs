using System.Collections.Concurrent;
using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Payments;

/// <summary>In-memory payment store. Swap for a database in a real system (the logic doesn't change).</summary>
public sealed class PaymentStore
{
    private readonly ConcurrentDictionary<string, Payment> _byId = new();
    private readonly ConcurrentDictionary<string, string> _idByClientReference = new();

    /// <summary>Adds the payment unless the merchant's idempotency key was already used; then returns the original.</summary>
    public (Payment Payment, bool Created) Add(Payment payment)
    {
        if (payment.ClientReference is { } reference)
        {
            var winnerId = _idByClientReference.GetOrAdd(reference, payment.Id);
            if (winnerId != payment.Id)
            {
                // Another request with the same key won the race (or came earlier). Wait for it to be stored.
                SpinWait.SpinUntil(() => _byId.ContainsKey(winnerId), TimeSpan.FromSeconds(1));
                return (_byId[winnerId], false);
            }
        }

        _byId[payment.Id] = payment;
        return (payment, true);
    }

    public Payment? Get(string id) => _byId.GetValueOrDefault(id);

    public IReadOnlyList<Payment> List(PaymentStatus? status = null, int limit = int.MaxValue) =>
        _byId.Values
            .Where(p => status is null || p.Status == status)
            .OrderByDescending(p => p.CreatedAt)
            .Take(limit)
            .ToList();

    /// <summary>Oldest first: the order the workers should process them in.</summary>
    public IReadOnlyList<Payment> WithStatus(PaymentStatus status) =>
        _byId.Values.Where(p => p.Status == status).OrderBy(p => p.CreatedAt).ToList();

    public IReadOnlyDictionary<string, int> CountsByStatus()
    {
        var counts = Enum.GetValues<PaymentStatus>().ToDictionary(s => s.ToString(), _ => 0);
        foreach (var p in _byId.Values) counts[p.Status.ToString()]++;
        return counts;
    }

    public void Clear()
    {
        _byId.Clear();
        _idByClientReference.Clear();
    }
}

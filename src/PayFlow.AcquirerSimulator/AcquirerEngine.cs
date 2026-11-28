using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using PayFlow.Contracts.Acquirer;

namespace PayFlow.AcquirerSimulator;

public sealed class AcquirerOptions
{
    public string Name { get; set; } = "Acquirer";
    public int LatencyMs { get; set; } = 60;
    public int SlowDelayMs { get; set; } = 5_000;
    public double FlakyFailureRate { get; set; } = 0.5;
}

/// <summary>
/// Behaves like a card acquirer / processor API:
///  - idempotent authorizations keyed by the Idempotency-Key header,
///  - issuer decline rules driven by test card tokens,
///  - a status lookup endpoint used for reconciliation,
///  - fault injection (Slow / Down / Flaky) controlled at runtime.
/// </summary>
public sealed class AcquirerEngine
{
    private readonly ConcurrentDictionary<string, StoredAuthorization> _store = new();
    private readonly object _settingsGate = new();
    private readonly ILogger<AcquirerEngine> _logger;
    private SimulatorSettings _settings;

    private long _received, _approved, _declined, _rejected503, _replays, _slow, _lookups;

    public AcquirerEngine(IOptions<AcquirerOptions> options, ILogger<AcquirerEngine> logger)
    {
        _logger = logger;
        var o = options.Value;
        Name = o.Name;
        _settings = new SimulatorSettings(SimulatorMode.Healthy, o.LatencyMs, o.SlowDelayMs, o.FlakyFailureRate);
    }

    public string Name { get; }

    public SimulatorSettings Settings
    {
        get { lock (_settingsGate) return _settings; }
    }

    public SimulatorSettings Update(SimulatorSettingsUpdate update)
    {
        lock (_settingsGate)
        {
            _settings = new SimulatorSettings(
                update.Mode ?? _settings.Mode,
                Math.Max(0, update.LatencyMs ?? _settings.LatencyMs),
                Math.Max(0, update.SlowDelayMs ?? _settings.SlowDelayMs),
                Math.Clamp(update.FlakyFailureRate ?? _settings.FlakyFailureRate, 0, 1));
            _logger.LogWarning("[{Acquirer}] simulator settings changed: {Settings}", Name, _settings);
            return _settings;
        }
    }

    public SimulatorStats Stats() => new(
        Name, Settings,
        Interlocked.Read(ref _received), Interlocked.Read(ref _approved), Interlocked.Read(ref _declined),
        Interlocked.Read(ref _rejected503), Interlocked.Read(ref _replays), Interlocked.Read(ref _slow),
        Interlocked.Read(ref _lookups), _store.Count);

    public void Reset()
    {
        _store.Clear();
        _received = _approved = _declined = _rejected503 = _replays = _slow = _lookups = 0;
        lock (_settingsGate) _settings = _settings with { Mode = SimulatorMode.Healthy };
    }

    public async Task<IResult> AuthorizeAsync(string? idempotencyKey, AuthorizeRequest request, HttpResponse response, CancellationToken aborted)
    {
        Interlocked.Increment(ref _received);
        var settings = Settings;

        // Fault injection happens BEFORE processing: a 503 guarantees nothing was charged.
        if (settings.Mode == SimulatorMode.Down ||
            (settings.Mode == SimulatorMode.Flaky && Random.Shared.NextDouble() < settings.FlakyFailureRate))
        {
            Interlocked.Increment(ref _rejected503);
            await Task.Delay(20, CancellationToken.None);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: $"{Name} temporarily unavailable", detail: "Request was not processed. Safe to retry.");
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"{AcquirerHeaders.IdempotencyKey} header is required");

        if (request.Amount <= 0 || request.Currency is not { Length: 3 } || string.IsNullOrWhiteSpace(request.CardToken))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid authorization request");

        var fresh = new StoredAuthorization(request, Decide(idempotencyKey, request));
        var stored = _store.GetOrAdd(idempotencyKey, fresh);

        if (!ReferenceEquals(stored, fresh))
        {
            // Same key seen before: never charge twice, return the original answer.
            if (stored.Request.Amount != request.Amount || !string.Equals(stored.Request.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Idempotency-Key reused with a different amount or currency");

            Interlocked.Increment(ref _replays);
            response.Headers[AcquirerHeaders.IdempotentReplayed] = "true";
            return Results.Ok(stored.Response);
        }

        Interlocked.Increment(ref stored.Response.Status == AuthorizationStatus.Approved ? ref _approved : ref _declined);

        try
        {
            if (settings.Mode == SimulatorMode.Slow)
            {
                // The card is ALREADY charged (stored above) but the answer is late.
                // If the caller gives up, it has no idea whether the payment went through.
                Interlocked.Increment(ref _slow);
                await Task.Delay(settings.SlowDelayMs, aborted);
            }
            else
            {
                await Task.Delay(Jitter(settings.LatencyMs), aborted);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[{Acquirer}] caller hung up before the answer for {Key} ({Status}) was sent",
                Name, idempotencyKey, stored.Response.Status);
            return Results.Empty;
        }

        return Results.Ok(stored.Response);
    }

    public IResult Lookup(string idempotencyKey)
    {
        Interlocked.Increment(ref _lookups);
        if (Settings.Mode == SimulatorMode.Down)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: $"{Name} temporarily unavailable");

        return _store.TryGetValue(idempotencyKey, out var stored)
            ? Results.Ok(stored.Response)
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No authorization with this key; it was never processed");
    }

    private AuthorizeResponse Decide(string key, AuthorizeRequest request)
    {
        // Issuer decisions. These are normal business answers from a HEALTHY acquirer.
        (string Code, string Reason)? decline = request.CardToken switch
        {
            "tok_insufficient_funds" => ("51", "Insufficient funds"),
            "tok_stolen_card" => ("43", "Stolen card, pick up"),
            "tok_do_not_honor" => ("05", "Do not honor"),
            "tok_expired_card" => ("54", "Expired card"),
            _ when request.Amount > 10_000m => ("61", "Exceeds withdrawal amount limit"),
            _ => null
        };

        return decline is { } d
            ? new AuthorizeResponse(key, Name, AuthorizationStatus.Declined, null, d.Code, d.Reason, DateTimeOffset.UtcNow)
            : new AuthorizeResponse(key, Name, AuthorizationStatus.Approved, Random.Shared.Next(100_000, 999_999).ToString(), null, null, DateTimeOffset.UtcNow);
    }

    private static int Jitter(int latencyMs) => latencyMs <= 0 ? 0 : latencyMs + Random.Shared.Next(-latencyMs / 4, latencyMs / 4 + 1);

    private sealed record StoredAuthorization(AuthorizeRequest Request, AuthorizeResponse Response);
}

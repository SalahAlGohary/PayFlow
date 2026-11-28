using System.Net;
using System.Net.Http.Json;
using PayFlow.Api.Options;
using PayFlow.Contracts.Acquirer;
using PayFlow.Resilience;

namespace PayFlow.Api.Acquirers;

/// <summary>The acquirer refused the request before processing it (503, 429, connection refused). Failing over is safe.</summary>
public sealed class AcquirerUnavailableException(string acquirer, string detail) : Exception($"{acquirer}: {detail}");

/// <summary>Timeout, 500/502/504 or a broken connection after sending. The card MAY have been charged.</summary>
public sealed class AcquirerOutcomeUnknownException(string acquirer, string detail) : Exception($"{acquirer}: {detail}");

/// <summary>The acquirer rejected our request as invalid (4xx). Our problem, not an outage: never trips the breaker.</summary>
public sealed class AcquirerRejectedException(string acquirer, int statusCode, string detail) : Exception($"{acquirer}: {detail}")
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// HTTP client for one acquirer. Every business call goes through this acquirer's own circuit breaker
/// and has a hard timeout. Admin calls (simulator control) bypass the breaker on purpose.
/// </summary>
public sealed class AcquirerClient
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly Uri _baseUri;

    public AcquirerClient(AcquirerEndpointOptions options, CircuitBreaker breaker, IHttpClientFactory httpFactory)
    {
        Name = options.Name;
        Priority = options.Priority;
        Timeout = TimeSpan.FromMilliseconds(options.TimeoutMs);
        Breaker = breaker;
        _httpFactory = httpFactory;
        _baseUri = new Uri(options.BaseUrl.EndsWith('/') ? options.BaseUrl : options.BaseUrl + "/");
    }

    public string Name { get; }
    public int Priority { get; }
    public TimeSpan Timeout { get; }
    public CircuitBreaker Breaker { get; }

    public static string HttpClientName(string acquirer) => $"acquirer:{acquirer}";

    /// <summary>What counts against the breaker. Declines are successful responses; 4xx are ignored.</summary>
    public static bool IsDependencyFailure(Exception ex) =>
        ex is AcquirerUnavailableException or AcquirerOutcomeUnknownException;

    public async Task<AuthorizeResponse> AuthorizeAsync(string idempotencyKey, AuthorizeRequest request, CancellationToken ct = default)
    {
        var response = await Breaker.ExecuteAsync(() =>
        {
            var message = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "v1/authorizations"))
            {
                Content = JsonContent.Create(request, options: ContractJson.Options)
            };
            message.Headers.Add(AcquirerHeaders.IdempotencyKey, idempotencyKey);
            return SendAsync(message, notFoundIsNull: false, ct);
        });
        return response!;
    }

    /// <summary>Status lookup used by reconciliation. Returns null when the acquirer never processed the key.</summary>
    public Task<AuthorizeResponse?> LookupAsync(string idempotencyKey, CancellationToken ct = default) =>
        Breaker.ExecuteAsync(() => SendAsync(
            new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, $"v1/authorizations/{Uri.EscapeDataString(idempotencyKey)}")),
            notFoundIsNull: true, ct));

    private async Task<AuthorizeResponse?> SendAsync(HttpRequestMessage request, bool notFoundIsNull, CancellationToken ct)
    {
        using var _ = request;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await Http.SendAsync(request, timeout.Token);

            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<AuthorizeResponse>(ContractJson.Options, timeout.Token)
                       ?? throw new AcquirerOutcomeUnknownException(Name, "empty response body");

            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            var status = (int)response.StatusCode;
            var detail = $"HTTP {status} {response.ReasonPhrase}";
            throw status switch
            {
                503 or 429 => new AcquirerUnavailableException(Name, detail),
                >= 500 => new AcquirerOutcomeUnknownException(Name, detail),
                _ => new AcquirerRejectedException(Name, status, detail)
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AcquirerOutcomeUnknownException(Name, $"no response within {Timeout.TotalMilliseconds:0} ms");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            // Could not even connect: nothing was sent.
            throw new AcquirerUnavailableException(Name, $"cannot connect ({ex.HttpRequestError})");
        }
        catch (HttpRequestException ex)
        {
            // The request may have reached the acquirer before the connection broke.
            throw new AcquirerOutcomeUnknownException(Name, $"transport error ({ex.HttpRequestError})");
        }
    }

    // ---- Simulator admin (not part of a real acquirer API; bypasses the breaker on purpose) --------

    public async Task<SimulatorStats> GetSimulatorStatsAsync(CancellationToken ct) =>
        (await Http.GetFromJsonAsync<SimulatorStats>(new Uri(_baseUri, "admin/stats"), ContractJson.Options, WithAdminTimeout(ct)))!;

    public async Task<SimulatorSettings> UpdateSimulatorAsync(SimulatorSettingsUpdate update, CancellationToken ct)
    {
        using var response = await Http.PutAsJsonAsync(new Uri(_baseUri, "admin/settings"), update, ContractJson.Options, WithAdminTimeout(ct));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SimulatorSettings>(ContractJson.Options, ct))!;
    }

    public async Task ResetSimulatorAsync(CancellationToken ct)
    {
        using var response = await Http.PostAsync(new Uri(_baseUri, "admin/reset"), null, WithAdminTimeout(ct));
        response.EnsureSuccessStatusCode();
    }

    private HttpClient Http
    {
        get
        {
            var client = _httpFactory.CreateClient(HttpClientName(Name));
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan; // we enforce our own per-call timeout
            return client;
        }
    }

    private static CancellationToken WithAdminTimeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        return cts.Token;
    }
}

using PayFlow.Api.Acquirers;
using PayFlow.Api.Endpoints;
using PayFlow.Api.Observability;
using PayFlow.Api.Options;
using PayFlow.Api.Payments;
using PayFlow.Api.Workers;
using PayFlow.Contracts.Acquirer;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o => ContractJson.Configure(o.SerializerOptions));
builder.Services.AddOptions<PayFlowOptions>().Bind(builder.Configuration.GetSection(PayFlowOptions.Section));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

// One named HttpClient per acquirer ("acquirer:Primary", ...) is created on demand by IHttpClientFactory.
builder.Services.AddHttpClient();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<CircuitEventLog>();
builder.Services.AddSingleton<AcquirerRegistry>();
builder.Services.AddSingleton<PaymentStore>();
builder.Services.AddSingleton<PaymentOrchestrator>();
builder.Services.AddHostedService<RetryQueueWorker>();
builder.Services.AddHostedService<ReconciliationWorker>();

var app = builder.Build();

app.UseDefaultFiles();   // wwwroot/index.html = live dashboard
app.UseStaticFiles();
app.MapOpenApi();        // /openapi/v1.json

app.MapPaymentEndpoints();
app.MapOperationsEndpoints();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();

app.Run();

/// <summary>Marker type so tests can host this app with WebApplicationFactory.</summary>
public sealed class PayFlowApiMarker;

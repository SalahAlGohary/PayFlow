using Microsoft.AspNetCore.Mvc;
using PayFlow.Api.Payments;
using PayFlow.Contracts.Acquirer;
using PayFlow.Contracts.Payments;

namespace PayFlow.Api.Endpoints;

public static class PaymentEndpoints
{
    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/payments").WithTags("Payments");

        group.MapPost("/", async (
                CreatePaymentRequest body,
                [FromHeader(Name = AcquirerHeaders.IdempotencyKey)] string? idempotencyKey,
                PaymentOrchestrator orchestrator,
                HttpResponse response) =>
            {
                try
                {
                    var (payment, replayed) = await orchestrator.CreateAsync(body, idempotencyKey);
                    if (replayed) response.Headers[AcquirerHeaders.IdempotentReplayed] = "true";

                    var view = payment.ToView();
                    var location = $"/api/payments/{view.Id}";
                    // 201 = final answer. 202 = accepted, final status comes later (poll the Location).
                    return view.Status is PaymentStatus.Queued or PaymentStatus.PendingReconciliation or PaymentStatus.Processing
                        ? Results.Accepted(location, view)
                        : Results.Created(location, view);
                }
                catch (PaymentValidationException ex)
                {
                    return Results.ValidationProblem(ex.Errors);
                }
                catch (IdempotencyConflictException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: ex.Message);
                }
            })
            .WithSummary("Authorize a card payment")
            .WithDescription("Routes to the primary acquirer, fails over to the secondary when its circuit is open or it returns 503, and queues the payment when no acquirer is available. Send an Idempotency-Key header to make retries safe.")
            .Produces<PaymentView>(StatusCodes.Status201Created)
            .Produces<PaymentView>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id}", (string id, PaymentStore store) =>
                store.Get(id) is { } p ? Results.Ok(p.ToView()) : Results.NotFound())
            .WithSummary("Get a payment with its routing history")
            .Produces<PaymentView>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/", (PaymentStatus? status, int? limit, PaymentStore store) =>
                store.List(status, Math.Clamp(limit ?? 50, 1, 1000)).Select(p => p.ToView()))
            .WithSummary("List recent payments, optionally filtered by status");

        group.MapGet("/stats", (PaymentStore store) => store.CountsByStatus())
            .WithSummary("Payment counts by status");

        return app;
    }
}

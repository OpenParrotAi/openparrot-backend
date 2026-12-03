using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;
using OpenParrot.Route.Data;
using Microsoft.EntityFrameworkCore;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the <c>/healthz</c> liveness route. Reports standard liveness fields.
/// </summary>
internal sealed class HealthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/readyz", async (RouteDbContext db, RouteExecutionContext execution, CancellationToken ct) =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var connected = await db.Database.CanConnectAsync(budget.Token);
                var pending = execution.HasPendingReconciliation || connected && await db.QueueItems.AnyAsync(x => x.ProcessGeneration != null
                    && x.ProcessGeneration != RouteExecutionContext.DefaultGeneration, budget.Token);
                return connected && !pending ? Results.Ok(new { status = "ready", service = "route" })
                    : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).WithName("RouteReadiness").Produces(StatusCodes.Status200OK).Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "Readiness: database reachable and abandoned claims reconciled";
            m.Tags = ["health"];
            m.Public = true;
        });
        routes.MapGet("/healthz", () => Results.Ok(new
        {
            status = "ok",
            service = "route"
        }))
        .WithName("Healthz")
        .WithOpenParrot(m =>
        {
            m.Summary = "Liveness";
            m.Description = "Reports the standard liveness fields.";
            m.Tags = new List<string> { "health" };
            m.Public = true;
        });
    }
}

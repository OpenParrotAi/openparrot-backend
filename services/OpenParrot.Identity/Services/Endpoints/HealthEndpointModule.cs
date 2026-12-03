using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the <c>/healthz</c> route. Liveness probe used by the platform's
/// orchestrator.
/// </summary>
internal sealed class HealthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "identity" }))
            .WithOpenParrot(m =>
            {
                m.Summary = "Liveness probe";
                m.Tags = new List<string> { "health" };
                m.Public = true;
            });
    }
}

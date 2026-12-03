using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the <c>/healthz</c> route. Liveness probe used by the platform's
/// orchestrator.
/// </summary>
internal sealed class HealthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "settings" }))
            .WithName("app.GetHealthz")
            .WithOpenParrot(m =>
            {
                m.Summary = "List healthz";
                m.Public = true;
                m.Tags = new List<string>
                {
                    "health",
                };
            });
    }
}

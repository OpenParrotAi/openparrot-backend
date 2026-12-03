using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/healthz</c> route. Liveness probe used by the platform's
/// orchestrator and the dev /health dashboard.
/// </summary>
internal sealed class HealthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/readyz", async (IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
            try
            {
                var checks = new[] { "Identity", "Session", "Route", "Egress" }.Select(async name =>
                {
                    var origin = config[$"OpenParrot:{name}BaseUrl"];
                    if (string.IsNullOrWhiteSpace(origin)) return false;
                    using var response = await client.GetAsync($"{origin.TrimEnd('/')}/{(name == "Route" ? "readyz" : "healthz")}", budget.Token);
                    return response.IsSuccessStatusCode;
                });
                return (await Task.WhenAll(checks)).All(x => x)
                    ? Results.Ok(new { status = "ready", service = "connect" })
                    : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).WithName("ConnectReadiness").Produces(StatusCodes.Status200OK).Produces(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "Readiness: core internal services reachable";
            m.Tags = ["health"];
            m.Public = true;
        });
        routes.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "connect" }))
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

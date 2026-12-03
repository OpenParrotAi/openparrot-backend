using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the dead-letter routes:
/// <list type="bullet">
///   <item><c>GET    /api/route/dead-letters</c></item>
///   <item><c>DELETE /api/route/dead-letters/{id}</c></item>
///   <item><c>POST   /api/route/dead-letters/{id}/replay</c></item>
///   <item><c>POST   /api/route/dead-letters/replay</c></item>
///   <item><c>DELETE /api/route/dead-letters</c></item>
/// </list>
/// </summary>
internal sealed class DeadLetterEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/dead-letters", async (
            HttpContext httpContext,
            RouteQueue queue,
            IConfiguration config,
            string? agentId,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.RouteAdmin, adminOnly: true);
            if (authResult is not null)
            {
                return authResult;
            }

            var rows = await queue.ListDeadLettersAsync(agentId, limit ?? 100, cancellationToken);
            var result = rows.Select(x => new
            {
                x.Id,
                x.AgentId,
                x.UserId,
                x.JobId,
                x.Message,
                Channel = (ChannelKind)x.Channel,
                x.AttemptCount,
                x.LastError,
                x.RequestedAt,
                x.FailedAt
            });

            return Results.Ok(result);
        })
        .WithName("GetDeadLetters")
        .WithOpenParrot(m =>
        {
            m.Summary = "List dead-lettered requests";
            m.Description = "Returns up to `?limit` (default 100) dead-letter records, optionally filtered by `?agentId`.";
            m.Tags = new List<string> { "route", "dead-letters" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RouteAdmin);
        });

        routes.MapDelete("/api/route/dead-letters/{id:long}", async (
            HttpContext httpContext,
            long id,
            RouteQueue queue,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.RouteAdmin, adminOnly: true);
            if (authResult is not null)
            {
                return authResult;
            }

            return await queue.DeleteDeadLetterAsync(id, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteDeadLetter")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete a single dead-letter entry";
            m.Description = "Returns 204 on success, 404 if the id is unknown.";
            m.Tags = new List<string> { "route", "dead-letters" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RouteAdmin);
        });

        routes.MapPost("/api/route/dead-letters/{id:long}/replay", async (
            HttpContext httpContext,
            long id,
            RouteQueue queue,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.RouteAdmin, adminOnly: true);
            if (authResult is not null)
            {
                return authResult;
            }

            var result = await queue.ReplayDeadLetterAsync(id, cancellationToken);
            return result is null ? Results.NotFound() : Results.Accepted("/api/route", result);
        })
        .WithName("ReplayDeadLetter")
        .WithOpenParrot(m =>
        {
            m.Summary = "Replay a single dead-letter entry";
            m.Description = "Re-enqueues the dead-lettered request with its original payload.";
            m.Tags = new List<string> { "route", "dead-letters" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RouteAdmin);
        });

        routes.MapPost("/api/route/dead-letters/replay", async (
            HttpContext httpContext,
            RouteQueue queue,
            IConfiguration config,
            string? agentId,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.RouteAdmin, adminOnly: true);
            if (authResult is not null)
            {
                return authResult;
            }

            var result = await queue.ReplayDeadLettersAsync(agentId, cancellationToken);
            return Results.Accepted("/api/route", result);
        })
        .WithName("ReplayDeadLetters")
        .WithOpenParrot(m =>
        {
            m.Summary = "Replay all dead-letter entries (optionally for one agent)";
            m.Description = "Use `?agentId=` to limit the replay to a single agent.";
            m.Tags = new List<string> { "route", "dead-letters" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RouteAdmin);
        });

        routes.MapDelete("/api/route/dead-letters", async (
            HttpContext httpContext,
            RouteQueue queue,
            IConfiguration config,
            string? agentId,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(httpContext, config, OpenParrotCapabilities.RouteAdmin, adminOnly: true);
            if (authResult is not null)
            {
                return authResult;
            }

            var deletedCount = await queue.DeleteDeadLettersAsync(agentId, cancellationToken);
            return Results.Ok(new { deletedCount, agentId });
        })
        .WithName("DeleteDeadLetters")
        .WithOpenParrot(m =>
        {
            m.Summary = "Bulk-delete dead-letter entries";
            m.Description = "Use `?agentId=` to limit the deletion. Returns the count of removed records.";
            m.Tags = new List<string> { "route", "dead-letters" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RouteAdmin);
        });
    }
}

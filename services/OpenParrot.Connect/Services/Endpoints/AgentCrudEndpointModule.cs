using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the agent configuration CRUD routes
/// (<c>/api/agents/{agentId}</c> GET / PUT / DELETE).
/// Non-admin users are scoped to their own agents; the PUT also supports
/// the <c>?createOnly</c> query parameter.
/// </summary>
internal sealed class AgentCrudEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin && !string.IsNullOrEmpty(principal.UserId))
            {
                var scoped = await store.GetForUserAsync(principal.UserId, agentId, cancellationToken);
                return scoped is null ? Results.NotFound() : Results.Ok(scoped);
            }

            var row = await store.GetAsync(agentId, cancellationToken);
            if (row is null) return Results.NotFound();
            return Results.Ok(row);
        })
        .WithName("GetAgent")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPut("/api/agents/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            AgentConfigurationUpsert request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.IsNullOrWhiteSpace(request.Description))
            {
                return Results.BadRequest(new { error = "description is required." });
            }

            if (string.IsNullOrWhiteSpace(request.Model))
            {
                return Results.BadRequest(new { error = "model is required." });
            }

            // For non-admin users, scope ownership to themselves: existing agent must be owned by them, and
            // the request's OwnerUserId is overridden to the caller's userId.
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                var lookupAgentId = string.IsNullOrWhiteSpace(request.PreviousAgentId) ? agentId : request.PreviousAgentId;
                var existing = await store.GetAsync(lookupAgentId, cancellationToken);
                if (existing is not null && !string.IsNullOrEmpty(existing.OwnerUserId) && existing.OwnerUserId != principal.UserId)
                {
                    return Results.NotFound();
                }
                if (existing is not null && string.IsNullOrEmpty(existing.OwnerUserId))
                {
                    // Shared/system agent — non-admins cannot modify.
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                request = request with { OwnerUserId = principal.UserId, OwnerUserIdSpecified = true };
            }

            try
            {
                var createOnly = bool.TryParse(httpContext.Request.Query["createOnly"], out var parsedCreateOnly) && parsedCreateOnly;
                var row = await store.UpsertAsync(agentId, request, cancellationToken, createOnly);
                return Results.Ok(row);
            }
            catch (AgentConfigurationConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAgent")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create or update an agent";
            m.Description = "Creates or updates an agent configuration. The description field is required and must contain non-whitespace text.";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapDelete("/api/agents/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var existing = await store.GetAsync(agentId, cancellationToken);
                if (existing is null) return Results.NotFound();
                if (string.IsNullOrEmpty(existing.OwnerUserId) || existing.OwnerUserId != principal.UserId)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }

            var deleted = await store.DeleteAsync(agentId, cancellationToken);
            return deleted ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteAgent")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });
    }
}

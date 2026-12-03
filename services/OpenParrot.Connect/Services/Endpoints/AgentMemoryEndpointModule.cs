using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the per-agent memory routes
/// (<c>/api/agents/{agentId}/memory</c> + <c>/memory/users</c>). The
/// effective user id is resolved via <see cref="PrincipalHelpers.ResolveMemoryUserId"/>
/// (admin / internal callers may target any user; non-admin users always
/// target themselves).
/// </summary>
internal sealed class AgentMemoryEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents/{agentId}/memory", async (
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

            var accessResult = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var resolvedUserId = PrincipalHelpers.ResolveMemoryUserId(httpContext, allowOverride: true);
            if (string.IsNullOrWhiteSpace(resolvedUserId))
            {
                return Results.BadRequest(new { error = "userId is required to access agent memory." });
            }

            try
            {
                var memory = await store.GetMemoryAsync(resolvedUserId, agentId, cancellationToken);
                return memory is null ? Results.NotFound() : Results.Ok(memory);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetAgentMemory")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId memory";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPut("/api/agents/{agentId}/memory", async (
            HttpContext httpContext,
            string agentId,
            AgentMemoryUpsert request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var resolvedUserId = PrincipalHelpers.ResolveMemoryUserId(httpContext, allowOverride: true);
            if (string.IsNullOrWhiteSpace(resolvedUserId))
            {
                return Results.BadRequest(new { error = "userId is required to update agent memory." });
            }

            try
            {
                var memory = await store.UpsertMemoryAsync(resolvedUserId, agentId, request, cancellationToken);
                return memory is null ? Results.NotFound() : Results.Ok(memory);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAgentMemory")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId memory";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapDelete("/api/agents/{agentId}/memory", async (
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

            var accessResult = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var resolvedUserId = PrincipalHelpers.ResolveMemoryUserId(httpContext, allowOverride: true);
            if (string.IsNullOrWhiteSpace(resolvedUserId))
            {
                return Results.BadRequest(new { error = "userId is required to delete agent memory." });
            }

            try
            {
                return await store.DeleteMemoryAsync(resolvedUserId, agentId, cancellationToken)
                    ? Results.NoContent()
                    : Results.NotFound();
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("DeleteAgentMemory")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId memory";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        // Admin: list all (user, agent) memory entries for an agent (e.g. for the assignment editor in UsersPage).
        routes.MapGet("/api/agents/{agentId}/memory/users", async (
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
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                return Results.Forbid();
            }

            try
            {
                return Results.Ok(await store.ListAgentMemoryUsersAsync(agentId, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("ListAgentMemoryUsers")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId memory users";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
}

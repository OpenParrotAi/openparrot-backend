using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the agent-list routes (<c>/api/agents</c> and
/// <c>/api/users/me/agents</c>). Admin / internal callers see every
/// agent; non-admin users see only the agents assigned to them.
/// </summary>
internal sealed class AgentListEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents", async (
            HttpContext httpContext,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var agentKindValue = httpContext.Request.Query["agentKind"].ToString();
            AgentKind? agentKind = null;
            if (!string.IsNullOrWhiteSpace(agentKindValue))
            {
                if (!Enum.TryParse<AgentKind>(agentKindValue, ignoreCase: true, out var parsedKind))
                {
                    return Results.BadRequest(new { error = "agentKind must be UserAgent or BackofficeAgent." });
                }

                agentKind = parsedKind;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin && !string.IsNullOrEmpty(principal.UserId))
            {
                var scoped = await store.ListForUserAsync(principal.UserId, cancellationToken, agentKind);
                return Results.Ok(scoped);
            }

            var rows = await store.ListAsync(cancellationToken, agentKind);
            return Results.Ok(rows);
        })
        .WithName("ListAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api agents";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapGet("/api/agents/{agentId}/delegation-targets", async (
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

            var owner = await store.GetAsync(agentId, cancellationToken);
            if (owner is null)
            {
                return Results.NotFound();
            }

            var allowlist = owner.DelegationAllowlist ?? [];
            var targets = new List<DelegationTargetOption>(allowlist.Count);
            foreach (var targetId in allowlist)
            {
                if (string.Equals(targetId, agentId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                AgentConfiguration? target;
                try
                {
                    target = await store.GetAsync(targetId, cancellationToken);
                }
                catch (AgentConfigurationValidationException)
                {
                    continue;
                }

                if (target is null)
                {
                    continue;
                }

                targets.Add(new DelegationTargetOption(target.AgentId, target.DisplayName, target.Description, target.Kind)
                {
                    AvatarUpdatedAt = target.AvatarUpdatedAt
                });
            }

            return Results.Ok(targets);
        })
        .WithName("ListAgentDelegationTargets")
        .WithOpenParrot(m =>
        {
            m.Summary = "List delegation targets allowed for an agent";
            m.Description = "Returns the agents the given agent may delegate to (its delegation allowlist), decorated with display metadata. Unknown allowlist entries are omitted.";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapGet("/api/users/me/agents", async (
            HttpContext httpContext,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await store.ListForUserAsync(userId, cancellationToken));
        })
        .WithName("ListOwnAssignedAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me agents";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
}

using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-agent document routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/agents/{agentId}/documents</c></item>
///   <item><c>GET    /api/settings/agents/{agentId}/documents/{documentType}</c></item>
///   <item><c>PUT    /api/settings/agents/{agentId}/documents/{documentType}</c></item>
///   <item><c>DELETE /api/settings/agents/{agentId}/documents/{documentType}</c></item>
/// </list>
/// </summary>
internal sealed class AgentDocumentEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/agents/{agentId}/documents", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await CanReadAgentAsync(httpContext, store, agentId, cancellationToken))
            {
                return Results.NotFound();
            }
            return Results.Ok(await store.ListAgentDocumentsAsync(agentId, cancellationToken));
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentsRead,
            OpenParrotCapabilities.AgentRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetAgentsBy_agentIdDocuments")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId documents";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentRuntimeRead);
        });

        routes.MapGet("/api/settings/agents/{agentId}/documents/{documentType}", async (
            HttpContext httpContext,
            string agentId,
            AgentDocumentType documentType,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await CanReadAgentAsync(httpContext, store, agentId, cancellationToken))
            {
                return Results.NotFound();
            }
            var document = await store.GetAgentDocumentAsync(agentId, documentType, cancellationToken);
            return document is null ? Results.NotFound() : Results.Ok(document);
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentsRead,
            OpenParrotCapabilities.AgentRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetAgentsBy_agentIdDocumentsBy_documentType")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId documents documentType";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentRuntimeRead);
        });

        routes.MapPut("/api/settings/agents/{agentId}/documents/{documentType}", async (
            HttpContext httpContext,
            string agentId,
            AgentDocumentType documentType,
            AgentDocumentUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                if (!await CanWriteAgentAsync(httpContext, store, agentId, cancellationToken))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                var document = await store.UpsertAgentDocumentAsync(agentId, documentType, request, cancellationToken);
                return document is null ? Results.NotFound() : Results.Ok(document);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentsWrite,
            OpenParrotCapabilities.AgentRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.PutAgentsBy_agentIdDocumentsBy_documentType")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId documents documentType";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentRuntimeWrite);
        });

        routes.MapDelete("/api/settings/agents/{agentId}/documents/{documentType}", async (
            HttpContext httpContext,
            string agentId,
            AgentDocumentType documentType,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await CanWriteAgentAsync(httpContext, store, agentId, cancellationToken))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            return await store.DeleteAgentDocumentAsync(agentId, documentType, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.AgentsWrite,
            OpenParrotCapabilities.AgentRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.DeleteAgentsBy_agentIdDocumentsBy_documentType")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId documents documentType";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentRuntimeWrite);
        });
    }

    private static async Task<bool> CanReadAgentAsync(
        HttpContext context,
        SettingsStore store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(principal.UserId))
        {
            return false;
        }
        var agent = await store.GetAgentAsync(agentId, cancellationToken);
        return agent is not null
            && (string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                || await store.GetAgentForUserAsync(principal.UserId, agentId, cancellationToken) is not null);
    }

    private static async Task<bool> CanWriteAgentAsync(
        HttpContext context,
        SettingsStore store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return true;
        }

        var agent = await store.GetAgentAsync(agentId, cancellationToken);
        return agent is not null
            && !string.IsNullOrWhiteSpace(principal.UserId)
            && string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal);
    }
}

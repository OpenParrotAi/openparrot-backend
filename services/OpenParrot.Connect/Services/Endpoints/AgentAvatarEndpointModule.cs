using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the per-agent avatar proxy routes
/// (<c>/api/agents/{agentId}/avatar</c>). All three methods are thin
/// reverse-proxies to the Settings service.
/// </summary>
internal sealed class AgentAvatarEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents/{agentId}/avatar", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var access = await EnsureVisibleAccessAsync(httpContext, store, agentId, cancellationToken);
            if (access is not null)
            {
                return access;
            }
            return await ProxyHelpers.ProxyAsync(httpContext, httpClientFactory, config, HttpMethod.Get, $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/agents/{Uri.EscapeDataString(agentId)}/avatar", forwardBody: false, requireInternalKey: true, ct: cancellationToken);
        })
        .RequireScope(OpenParrotCapabilities.AgentsRead)
        .WithName("app.GetBy_agentIdAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId avatar";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapPut("/api/agents/{agentId}/avatar", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var access = await EnsureOwnerAccessAsync(httpContext, store, agentId, cancellationToken);
            if (access is not null)
            {
                return access;
            }
            return await ProxyHelpers.ProxyAsync(httpContext, httpClientFactory, config, HttpMethod.Put, $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/agents/{Uri.EscapeDataString(agentId)}/avatar", forwardBody: true, requireInternalKey: true, ct: cancellationToken);
        })
        .RequireScope(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.PutBy_agentIdAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId avatar";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapDelete("/api/agents/{agentId}/avatar", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var access = await EnsureOwnerAccessAsync(httpContext, store, agentId, cancellationToken);
            if (access is not null)
            {
                return access;
            }
            return await ProxyHelpers.ProxyAsync(httpContext, httpClientFactory, config, HttpMethod.Delete, $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/agents/{Uri.EscapeDataString(agentId)}/avatar", forwardBody: false, requireInternalKey: true, ct: cancellationToken);
        })
        .RequireScope(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.DeleteBy_agentIdAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId avatar";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });
    }

    private static async Task<IResult?> EnsureOwnerAccessAsync(
        HttpContext context,
        AgentSettingsGateway store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var agent = await store.GetAsync(agentId, cancellationToken);
        if (agent is null)
        {
            return Results.NotFound();
        }

        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!principal.IsAdmin)
        {
            return !string.IsNullOrWhiteSpace(principal.UserId)
                && string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                    ? null
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return null;
    }

    private static async Task<IResult?> EnsureVisibleAccessAsync(
        HttpContext context,
        AgentSettingsGateway store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var agent = await store.GetAsync(agentId, cancellationToken);
        if (agent is null)
        {
            return Results.NotFound();
        }

        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (principal.IsAdmin)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(principal.UserId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal))
        {
            return null;
        }

        return await store.GetForUserAsync(principal.UserId, agentId, cancellationToken) is null
            ? Results.NotFound()
            : null;
    }
}

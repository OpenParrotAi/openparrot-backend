using OpenParrot.Shared.Contracts;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the per-agent channel binding routes
/// (<c>/api/admin/settings/agents/{agentId}/channels[/{channelKind}]</c>).
/// Bindings route outbound traffic for a given channel kind to a
/// specific Telegram/email profile.
/// </summary>
internal sealed class AgentChannelBindingEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/settings/agents/{agentId}/channels", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.AgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return Results.Ok(await gateway.ListAgentChannelBindingsAsync(agentId, cancellationToken));
        })
        .WithName("ListAgentChannelBindings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels";
            m.Tags = new List<string>
            {
                "agents",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapGet("/api/admin/settings/agents/{agentId}/channels/{channelKind}", async (
            HttpContext httpContext,
            string agentId,
            string channelKind,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.AgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<SettingsChannelKind>(channelKind, true, out var parsedChannelKind))
            {
                return Results.BadRequest($"Unknown channel kind '{channelKind}'.");
            }

            var binding = await gateway.GetAgentChannelBindingAsync(agentId, parsedChannelKind, cancellationToken);
            return binding is null ? Results.NotFound() : Results.Ok(binding);
        })
        .WithName("GetAgentChannelBinding")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels channelKind";
            m.Tags = new List<string>
            {
                "agents",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapPut("/api/admin/settings/agents/{agentId}/channels/{channelKind}", async (
            HttpContext httpContext,
            string agentId,
            string channelKind,
            AgentChannelBindingUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.AgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<SettingsChannelKind>(channelKind, true, out var parsedChannelKind))
            {
                return Results.BadRequest($"Unknown channel kind '{channelKind}'.");
            }

            try
            {
                var binding = await gateway.UpsertAgentChannelBindingAsync(agentId, parsedChannelKind, request, cancellationToken);
                return binding is null ? Results.NotFound() : Results.Ok(binding);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("UpsertAgentChannelBinding")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels channelKind";
            m.Tags = new List<string>
            {
                "agents",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapDelete("/api/admin/settings/agents/{agentId}/channels/{channelKind}", async (
            HttpContext httpContext,
            string agentId,
            string channelKind,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.AgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<SettingsChannelKind>(channelKind, true, out var parsedChannelKind))
            {
                return Results.BadRequest($"Unknown channel kind '{channelKind}'.");
            }

            try
            {
                return await gateway.DeleteAgentChannelBindingAsync(agentId, parsedChannelKind, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("DeleteAgentChannelBinding")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels channelKind";
            m.Tags = new List<string>
            {
                "agents",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });
    }
}

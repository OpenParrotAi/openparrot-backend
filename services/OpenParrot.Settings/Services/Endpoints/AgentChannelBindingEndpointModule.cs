using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-agent channel binding + runtime-channel routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/agents/{agentId}/channels</c></item>
///   <item><c>GET /api/settings/agents/{agentId}/channels/{channelKind}</c></item>
///   <item><c>PUT /api/settings/agents/{agentId}/channels/{channelKind}</c></item>
///   <item><c>DELETE /api/settings/agents/{agentId}/channels/{channelKind}</c></item>
///   <item><c>GET /api/settings/runtime/agents/{agentId}/channels/telegram</c></item>
///   <item><c>GET /api/settings/runtime/channels/telegram/{channelId}</c></item>
///   <item><c>GET /api/settings/runtime/users/{userId}/channels/telegram</c></item>
/// </list>
/// </summary>
internal sealed class AgentChannelBindingEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/agents/{agentId}/channels", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanReadAgentAsync(httpContext, store, agentId, cancellationToken))
            {
                return Results.NotFound();
            }

            var bindings = await store.ListAgentChannelBindingsAsync(agentId, cancellationToken);
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var visible = new List<AgentChannelBindingRecord>();
                foreach (var binding in bindings.Where(binding => binding.ChannelKind == SettingsChannelKind.Email))
                {
                    if (await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, binding.ChannelId, cancellationToken))
                    {
                        visible.Add(binding);
                    }
                }
                bindings = visible;
            }
            return Results.Ok(bindings);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsRead)
        .WithName("app.GetAgentsBy_agentIdChannels")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapGet("/api/settings/agents/{agentId}/channels/{channelKind}", async (
            HttpContext httpContext,
            string agentId,
            SettingsChannelKind channelKind,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanReadAgentAsync(httpContext, store, agentId, cancellationToken))
            {
                return Results.NotFound();
            }
            var binding = await store.GetAgentChannelBindingAsync(agentId, channelKind, cancellationToken);
            var principal = OpenParrotPrincipal.From(httpContext);
            if (binding is not null
                && principal?.Kind == OpenParrotPrincipalKind.User
                && !principal.IsAdmin
                && (channelKind != SettingsChannelKind.Email
                    || !await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, binding.ChannelId, cancellationToken)))
            {
                return Results.NotFound();
            }
            return binding is null ? Results.NotFound() : Results.Ok(binding);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsRead)
        .WithName("app.GetAgentsBy_agentIdChannelsBy_channelKind")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels channelKind";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapPut("/api/settings/agents/{agentId}/channels/{channelKind}", async (
            HttpContext httpContext,
            string agentId,
            SettingsChannelKind channelKind,
            AgentChannelBindingUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin
                    && (channelKind != SettingsChannelKind.Email
                        || !await SettingsResourceAuthorization.CanWriteAgentAsync(httpContext, store, agentId, cancellationToken)
                        || !await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, request.ChannelId, cancellationToken)))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                var binding = await store.UpsertAgentChannelBindingAsync(agentId, channelKind, request, cancellationToken);
                return binding is null ? Results.NotFound() : Results.Ok(binding);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.PutAgentsBy_agentIdChannelsBy_channelKind")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels channelKind";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapDelete("/api/settings/agents/{agentId}/channels/{channelKind}", async (
            HttpContext httpContext,
            string agentId,
            SettingsChannelKind channelKind,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var binding = await store.GetAgentChannelBindingAsync(agentId, channelKind, cancellationToken);
                if (channelKind != SettingsChannelKind.Email
                    || binding is null
                    || !await SettingsResourceAuthorization.CanWriteAgentAsync(httpContext, store, agentId, cancellationToken)
                    || !await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, binding.ChannelId, cancellationToken))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }
            return await store.DeleteAgentChannelBindingAsync(agentId, channelKind, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.DeleteAgentsBy_agentIdChannelsBy_channelKind")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId channels channelKind";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapGet("/api/settings/runtime/agents/{agentId}/channels/telegram/summary", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            var binding = await store.GetAgentChannelBindingAsync(agentId, SettingsChannelKind.Telegram, cancellationToken);
            if (binding is not { Enabled: true })
            {
                return Results.NotFound();
            }

            var channel = await store.GetTelegramChannelAsync(binding.ChannelId, cancellationToken);
            // Route only needs routing metadata. The credential-bearing runtime
            // endpoint below remains exclusive to Egress.
            return channel is not { Enabled: true }
                ? Results.NotFound()
                : Results.Ok(channel with { BotTokenPreview = null });
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.AgentRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("runtime.GetAgentTelegramSummary")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get Telegram routing metadata without credentials";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentRuntimeRead);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/agents/{agentId}/channels/telegram", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var binding = await store.GetTelegramRuntimeBindingAsync(agentId, cancellationToken);
            return binding is null ? Results.NotFound() : Results.Ok(binding);
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.TelegramRuntimeSend,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeAgentsBy_agentIdChannelsTelegram")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime agents agentId channels telegram";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramRuntimeSend);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/channels/telegram/{channelId}", async (
            HttpContext httpContext,
            string channelId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var binding = await store.GetTelegramChannelRuntimeAsync(channelId, cancellationToken);
            return binding is null ? Results.NotFound() : Results.Ok(binding);
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.TelegramRuntimeSend,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeChannelsTelegramBy_channelId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime channels telegram channelId";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramRuntimeSend);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/users/{userId}/channels/telegram", async (
            HttpContext httpContext,
            string userId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await store.ListScheduledTelegramDeliveryTargetsAsync(userId, cancellationToken));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.TelegramRuntimeSend,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetRuntimeUsersBy_userIdChannelsTelegram")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime users userId channels telegram";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramRuntimeSend);
            m.Internal = true;
        });
    }
}

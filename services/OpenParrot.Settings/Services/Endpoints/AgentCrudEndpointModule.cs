using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the agent CRUD + avatar routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/agents</c></item>
///   <item><c>GET    /api/settings/agents/{agentId}</c></item>
///   <item><c>PUT    /api/settings/agents/{agentId}</c></item>
///   <item><c>DELETE /api/settings/agents/{agentId}</c></item>
///   <item><c>GET    /api/settings/agents/{agentId}/avatar</c></item>
///   <item><c>PUT    /api/settings/agents/{agentId}/avatar</c></item>
///   <item><c>DELETE /api/settings/agents/{agentId}/avatar</c></item>
///   <item><c>GET    /api/settings/agents/{agentId}/memory/users</c></item>
/// </list>
/// Avatar upload delegates to <see cref="AvatarProcessor"/>.
/// </summary>
internal sealed class AgentCrudEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/agents", async (
            HttpContext httpContext,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var forUserId = httpContext.Request.Query["forUserId"].ToString();
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                forUserId = principal.UserId;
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

            if (!string.IsNullOrWhiteSpace(forUserId))
            {
                return Results.Ok(await store.ListAgentsForUserAsync(forUserId, cancellationToken, agentKind));
            }
            return Results.Ok(await store.ListAgentsAsync(cancellationToken, agentKind));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsRead)
        .WithName("app.GetAgents")
        .WithOpenParrot(m =>
        {
            m.Summary = "List agents";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapGet("/api/settings/agents/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var forUserId = httpContext.Request.Query["forUserId"].ToString();
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                forUserId = principal.UserId;
            }
            var agent = string.IsNullOrWhiteSpace(forUserId)
                ? await store.GetAgentAsync(agentId, cancellationToken)
                : await store.GetAgentForUserAsync(forUserId, agentId, cancellationToken);
            return agent is null ? Results.NotFound() : Results.Ok(agent);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsRead)
        .WithName("app.GetAgentsBy_agentId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapPut("/api/settings/agents/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            AgentConfigurationUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
                {
                    if (string.IsNullOrWhiteSpace(principal.UserId))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    var existing = await store.GetAgentAsync(agentId, cancellationToken);
                    if (existing is not null
                        && !string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    request = request with
                    {
                        OwnerUserId = principal.UserId,
                        OwnerUserIdSpecified = true
                    };
                }

                var createOnly = bool.TryParse(httpContext.Request.Query["createOnly"], out var parsedCreateOnly) && parsedCreateOnly;
                return Results.Ok(await store.UpsertAgentAsync(agentId, request, cancellationToken, createOnly));
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.PutAgentsBy_agentId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create or update an agent";
            m.Description = "Creates or updates a Settings-backed agent configuration. The description field is required and must contain non-whitespace text.";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapDelete("/api/settings/agents/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
                {
                    var existing = await store.GetAgentAsync(agentId, cancellationToken);
                    if (existing is null)
                    {
                        return Results.NotFound();
                    }
                    if (string.IsNullOrWhiteSpace(principal.UserId)
                        || !string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }
                }

                return await store.DeleteAgentAsync(agentId, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.DeleteAgentsBy_agentId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapGet("/api/settings/agents/{agentId}/avatar", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
                {
                    var agent = await store.GetAgentAsync(agentId, cancellationToken);
                    if (string.IsNullOrWhiteSpace(principal.UserId)
                        || agent is null
                        || (!string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                            && await store.GetAgentForUserAsync(principal.UserId, agentId, cancellationToken) is null))
                    {
                        return Results.NotFound();
                    }
                }

                var avatar = await store.GetAgentAvatarAsync(agentId, cancellationToken);
                return avatar is null ? Results.NotFound() : Results.File(avatar.Content, avatar.ContentType, enableRangeProcessing: false);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsRead)
        .WithName("app.GetAgentsBy_agentIdAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get an agent avatar";
            m.Description = "Returns stored avatar bytes, including existing animated GIFs.";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });

        routes.MapPut("/api/settings/agents/{agentId}/avatar", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!httpContext.Request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "Avatar upload must use multipart/form-data." });
            }

            var form = await httpContext.Request.ReadFormAsync(cancellationToken);
            var file = form.Files.GetFile("avatar");
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "Avatar file is required." });
            }

            if (file.Length > 8 * 1024 * 1024)
            {
                return Results.BadRequest(new { error = "Avatar file must not exceed 8 MB." });
            }

            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
                {
                    var existing = await store.GetAgentAsync(agentId, cancellationToken);
                    if (existing is null)
                    {
                        return Results.NotFound();
                    }
                    if (string.IsNullOrWhiteSpace(principal.UserId)
                        || !string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }
                }

                var crop = AvatarCrop.FromForm(form);
                await using var stream = file.OpenReadStream();
                var processed = await AvatarProcessor.ProcessAsync(stream, file.ContentType, crop, cancellationToken);
                var updated = await store.UpsertAgentAvatarAsync(agentId, processed.ContentType, processed.Content, cancellationToken);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.PutAgentsBy_agentIdAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Upload or replace an agent avatar";
            m.Description = "GIF, PNG or JPEG, up to 8 MB and 40 megapixels. Cropped to 100x100. Animated uploads use only the first frame; GIF inputs are stored as PNG.";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapDelete("/api/settings/agents/{agentId}/avatar", async (
            HttpContext httpContext,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
                {
                    var existing = await store.GetAgentAsync(agentId, cancellationToken);
                    if (existing is null)
                    {
                        return Results.NotFound();
                    }
                    if (string.IsNullOrWhiteSpace(principal.UserId)
                        || !string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }
                }

                return await store.DeleteAgentAvatarAsync(agentId, cancellationToken)
                    ? Results.NoContent()
                    : Results.NotFound();
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsWrite)
        .WithName("app.DeleteAgentsBy_agentIdAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete an agent avatar";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsWrite);
        });

        routes.MapGet("/api/settings/agents/{agentId}/memory/users", async (
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.ListUserAgentMemorySummariesAsync(agentId, userId: null, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.AgentsRead, adminOnly: true)
        .WithName("app.GetAgentsBy_agentIdMemoryUsers")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agents agentId memory users";
            m.Tags = new List<string> { "agents" };
            m.RequiredScopes.Add(OpenParrotCapabilities.AgentsRead);
        });
    }
}

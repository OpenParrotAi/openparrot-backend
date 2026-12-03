using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the user-vault profile routes:
/// <list type="bullet">
///   <item><c>/api/users/me/vault</c> (own profile, plus probe)</item>
///   <item><c>/api/users/{userId}/vault</c> (admin / scoped access)</item>
/// </list>
/// </summary>
internal sealed class VaultProfileEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPut("/api/users/me/vault/preferences", async (
            HttpContext context, PersonalVaultPreferences request,
            AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite);
            if (denied is not null) return denied;
            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
            if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var scoped = PrincipalHelpers.EnsureUserScopedSettingsAccess(context, userId); if (scoped is not null) return scoped;
            try
            {
                var profile = await gateway.UpdatePersonalVaultPreferencesAsync(userId, request, ct);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (AgentConfigurationValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (AgentConfigurationConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).WithName("UpdateOwnPersonalVaultPreferences").WithOpenParrot(m =>
        {
            m.Summary = "Update personal vault preferences";
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapPut("/api/users/{userId}/vault/preferences", async (
            HttpContext context, string userId, PersonalVaultPreferences request,
            AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite);
            if (denied is not null) return denied;

            if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var scoped = PrincipalHelpers.EnsureUserScopedSettingsAccess(context, userId); if (scoped is not null) return scoped;
            try
            {
                var profile = await gateway.UpdatePersonalVaultPreferencesAsync(userId, request, ct);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (AgentConfigurationValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (AgentConfigurationConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).WithName("UpdateUserPersonalVaultPreferences").WithOpenParrot(m =>
        {
            m.Summary = "Update personal vault preferences";
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapPut("/api/users/{userId}/vault/policy", async (
            HttpContext context, string userId, PersonalVaultPolicy request,
            AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite);
            if (denied is not null) return denied;

            if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (OpenParrotPrincipal.From(context)?.IsAdmin != true) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var profile = await gateway.UpdatePersonalVaultPolicyAsync(userId, request, ct);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (AgentConfigurationValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (AgentConfigurationConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).WithName("UpdateUserPersonalVaultPolicy").WithOpenParrot(m =>
        {
            m.Summary = "Update personal vault policy";
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapGet("/api/users/me/vault", async (
            HttpContext httpContext,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.VaultRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var profile = await gateway.GetUserVaultProfileAsync(userId, cancellationToken);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetOwnVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me vault";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultRead);
        });

        routes.MapPut("/api/users/me/vault", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("UpsertOwnVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me vault";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapDelete("/api/users/me/vault", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("DeleteOwnVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me vault";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapPost("/api/users/me/vault/probe", async (
            HttpContext httpContext,
            UserVaultProbeRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspace,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.VaultRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var profile = await gateway.GetUserVaultProfileAsync(userId, cancellationToken);
                if (profile is null)
                {
                    return Results.NotFound();
                }

                if (!profile.Enabled || !string.Equals(request.WorkspaceId, profile.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new { error = "Only the active immutable workspace ID can be probed." });
                }

                return Results.Ok(await workspace.ProbeAsync(userId, profile.WorkspaceId, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("ProbeOwnVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me vault probe";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultRead);
        });

        routes.MapGet("/api/users/{userId}/vault", async (
            HttpContext httpContext,
            string userId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.VaultRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = PrincipalHelpers.EnsureUserScopedSettingsAccess(httpContext, userId);
            if (accessResult is not null)
            {
                return accessResult;
            }

            try
            {
                var profile = await gateway.GetUserVaultProfileAsync(userId, cancellationToken);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetUserVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vault";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultRead);
        });

        routes.MapPut("/api/users/{userId}/vault", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("UpsertUserVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vault";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapDelete("/api/users/{userId}/vault", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("DeleteUserVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vault";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapPost("/api/users/{userId}/vault/probe", async (
            HttpContext httpContext,
            string userId,
            UserVaultProbeRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspace,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.VaultRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = PrincipalHelpers.EnsureUserScopedSettingsAccess(httpContext, userId);
            if (accessResult is not null)
            {
                return accessResult;
            }

            try
            {
                var profile = await gateway.GetUserVaultProfileAsync(userId, cancellationToken);
                if (profile is null)
                {
                    return Results.NotFound();
                }

                if (!profile.Enabled || !string.Equals(request.WorkspaceId, profile.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new { error = "Only the active immutable workspace ID can be probed." });
                }

                return Results.Ok(await workspace.ProbeAsync(userId, profile.WorkspaceId, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("ProbeUserVaultProfile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vault probe";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultRead);
        });
    }

}

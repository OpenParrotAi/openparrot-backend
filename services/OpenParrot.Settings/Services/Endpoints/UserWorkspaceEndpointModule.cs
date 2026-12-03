using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the user-vault profile routes (legacy personal-vault CRUD, plus
/// the per-user workspace profiles):
/// <list type="bullet">
///   <item><c>GET    /api/settings/users/{userId}/vault</c></item>
///   <item><c>PUT    /api/settings/users/{userId}/vault</c></item>
///   <item><c>DELETE /api/settings/users/{userId}/vault</c></item>
///   <item><c>GET    /api/settings/users/{userId}/workspaces</c></item>
///   <item><c>GET    /api/settings/users/{userId}/workspaces/{workspaceId}</c></item>
///   <item><c>POST   /api/settings/users/{userId}/workspaces</c></item>
///   <item><c>PUT    /api/settings/users/{userId}/workspaces/{workspaceId}/staged</c></item>
///   <item><c>PUT    /api/settings/users/{userId}/workspaces/{workspaceId}</c></item>
///   <item><c>PATCH  /api/settings/users/{userId}/workspaces/{workspaceId}</c></item>
///   <item><c>DELETE /api/settings/users/{userId}/workspaces/{workspaceId}</c></item>
/// </list>
/// </summary>
internal sealed class UserWorkspaceEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPut("/api/settings/users/{userId}/vault/preferences", async (
            HttpContext context, string userId, PersonalVaultPreferences request,
            SettingsStore store, CancellationToken ct) =>
        {
            var principal = OpenParrotPrincipal.From(context);
            if (principal is null || (principal.Kind != OpenParrotPrincipalKind.Internal
                && (!principal.IsAdmin && !string.Equals(principal.UserId, userId, StringComparison.Ordinal))))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var profile = await store.UpdatePersonalVaultPreferencesAsync(userId, request, ct);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (SettingsValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (SettingsConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).RequireSettingsCapability(OpenParrotCapabilities.VaultWrite).WithName("UpdatePersonalVaultPreferences").WithOpenParrot(m =>
        {
            m.Summary = "Update personal vault preferences";
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapPut("/api/settings/users/{userId}/vault/policy", async (
            HttpContext context, string userId, PersonalVaultPolicy request,
            SettingsStore store, CancellationToken ct) =>
        {
            var principal = OpenParrotPrincipal.From(context);
            if (principal is null || (principal.Kind != OpenParrotPrincipalKind.Internal
                && (!principal.IsAdmin)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var profile = await store.UpdatePersonalVaultPolicyAsync(userId, request, ct);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (SettingsValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (SettingsConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).RequireSettingsCapability(OpenParrotCapabilities.VaultWrite).WithName("UpdatePersonalVaultPolicy").WithOpenParrot(m =>
        {
            m.Summary = "Update personal vault policy";
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapGet("/api/settings/users/{userId}/vault", async (
            HttpContext httpContext,
            string userId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            userId = ResolveUserId(httpContext, userId);
            try
            {
                var profile = await store.GetUserVaultProfileAsync(userId, cancellationToken);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.VaultRead,
            allowedInternalServices:
            [
                OpenParrotServicePrincipals.Route,
                OpenParrotServicePrincipals.Workspace
            ])
        .WithName("app.GetUsersBy_userIdVault")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId vault";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultRead);
        });

        routes.MapPut("/api/settings/users/{userId}/vault", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .RequireSettingsCapability(OpenParrotCapabilities.VaultWrite)
        .WithName("app.PutUsersBy_userIdVault")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId vault";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapDelete("/api/settings/users/{userId}/vault", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.VaultWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .RequireSettingsCapability(OpenParrotCapabilities.VaultWrite)
        .WithName("app.DeleteUsersBy_userIdVault")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId vault";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.VaultWrite);
        });

        routes.MapGet("/api/settings/users/{userId}/workspaces", async (
            HttpContext httpContext,
            string userId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            userId = ResolveUserId(httpContext, userId);
            try
            {
                return Results.Ok(await store.ListUserWorkspaceProfilesAsync(userId, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.WorkspacesRead,
            adminOnly: false,
            OpenParrotServicePrincipals.Workspace)
        .WithName("app.GetUsersBy_userIdWorkspaces")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId workspaces";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapGet("/api/settings/users/{userId}/workspaces/{workspaceId}", async (
            HttpContext httpContext,
            string userId,
            string workspaceId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            userId = ResolveUserId(httpContext, userId);
            try
            {
                var profile = await store.GetUserWorkspaceProfileAsync(userId, workspaceId, cancellationToken);
                return profile is null ? Results.NotFound() : Results.Ok(profile);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.WorkspacesRead,
            adminOnly: false,
            OpenParrotServicePrincipals.Workspace)
        .WithName("app.GetUsersBy_userIdWorkspacesBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId workspaces workspaceId";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapPost("/api/settings/users/{userId}/workspaces", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspacesWrite)
        .WithName("app.PostUsersBy_userIdWorkspaces")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId workspaces";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPut("/api/settings/users/{userId}/workspaces/{workspaceId}/staged", async (
            HttpContext httpContext,
            string userId,
            string workspaceId,
            UserWorkspaceCreateRequest request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            userId = ResolveUserId(httpContext, userId);
            var denied = AuthorizeStagedPublication(httpContext, userId, workspaceId);
            if (denied is not null) return denied;

            try
            {
                return Results.Ok(await store.PublishStagedUserWorkspaceProfileAsync(
                    userId,
                    workspaceId,
                    request,
                    cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .Produces<UserWorkspaceProfile>()
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspacesWrite)
        .WithName("app.PutUsersBy_userIdWorkspacesBy_workspaceIdStaged")
        .WithOpenParrot(m =>
        {
            m.Summary = "Publish a staged user workspace";
            m.Description = "Idempotently publishes Settings metadata for an exact workspace UUID after storage staging. Requires a Connect-delegated user token with exact user/workspace resources; the legacy internal key is accepted only for mesh-disabled Development local-source runs.";
            m.Tags = new List<string> { "users", "workspaces" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPut("/api/settings/users/{userId}/workspaces/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspacesWrite)
        .WithName("app.PutUsersBy_userIdWorkspacesBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId workspaces workspaceId";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPatch("/api/settings/users/{userId}/workspaces/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspacesWrite)
        .WithName("app.PatchUsersBy_userIdWorkspacesBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId workspaces workspaceId";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapDelete("/api/settings/users/{userId}/workspaces/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .RequireSettingsCapability(OpenParrotCapabilities.WorkspacesWrite)
        .WithName("app.DeleteUsersBy_userIdWorkspacesBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get users userId workspaces workspaceId";
            m.Tags = new List<string> { "users" };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });
    }

    private static string ResolveUserId(HttpContext context, string requestedUserId)
    {
        var principal = OpenParrotPrincipal.From(context);
        return principal?.Kind == OpenParrotPrincipalKind.User
            && !principal.IsAdmin
            && !string.IsNullOrWhiteSpace(principal.UserId)
                ? principal.UserId
                : requestedUserId;
    }

    private static IResult? AuthorizeStagedPublication(
        HttpContext context,
        string userId,
        string workspaceId)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind == OpenParrotPrincipalKind.User)
        {
            // Let the store retain its 400 response for malformed UUIDs. A valid
            // staged publication must carry both exact delegated resources.
            if (!Guid.TryParse(workspaceId, out var parsedWorkspaceId)) return null;
            return principal.IsDelegated
                && string.Equals(
                    principal.AuthorizedParty,
                    OpenParrotServicePrincipals.Connect,
                    StringComparison.OrdinalIgnoreCase)
                && principal.Resources.Contains($"user:{userId}", StringComparer.Ordinal)
                && principal.Resources.Contains(
                    $"workspace:{parsedWorkspaceId:D}",
                    StringComparer.OrdinalIgnoreCase)
                    ? null
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var environment = context.RequestServices.GetService<IHostEnvironment>();
        return principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                configuration,
                environment)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
    }
}

using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the workspace catalog routes:
/// <list type="bullet">
///   <item><c>/api/users/me/vaults</c></item>
///   <item><c>/api/users/{userId}/vaults[/{workspaceId}]</c></item>
///   <item><c>/api/workspaces[/{workspaceId}]</c> (current-user list / create / rename / delete)</item>
/// </list>
/// Workspace content (entries, files, folders, imports) lives in
/// <see cref="WorkspaceContentEndpointModule"/>.
/// </summary>
internal sealed class WorkspaceCatalogEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/users/me/vaults", async (
            HttpContext httpContext,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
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
                return Results.Ok(await gateway.ListUserWorkspaceProfilesAsync(userId, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("app.GetMeVaults")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me vaults";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapPost("/api/users/me/vaults", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("app.PostMeVaults")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me vaults";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapGet("/api/users/{userId}/vaults", async (
            HttpContext httpContext,
            string userId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var scopedAccessResult = PrincipalHelpers.EnsureUserScopedSettingsAccess(httpContext, userId);
            if (scopedAccessResult is not null)
            {
                return scopedAccessResult;
            }

            try
            {
                return Results.Ok(await gateway.ListUserWorkspaceProfilesAsync(userId, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("app.GetBy_userIdVaults")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vaults";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapPost("/api/users/{userId}/vaults", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("app.PostBy_userIdVaults")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vaults";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPut("/api/users/{userId}/vaults/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("app.PutBy_userIdVaultsBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vaults workspaceId";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPatch("/api/users/{userId}/vaults/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("app.PatchBy_userIdVaultsBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vaults workspaceId";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapDelete("/api/users/{userId}/vaults/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("app.DeleteBy_userIdVaultsBy_workspaceId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get userId vaults workspaceId";
            m.Tags = new List<string>
            {
                "{userId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapGet("/api/workspaces", async (
            HttpContext httpContext,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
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
                var profiles = await gateway.ListUserWorkspaceProfilesAsync(userId, cancellationToken);
                var catalog = WorkspaceProfileProjection.From(profiles).ToList();
                catalog.Add(new WorkspaceProfile(
                    "workflow-results",
                    "Workflow results",
                    userId,
                    "readWrite",
                    "workflowResults",
                    false,
                    DateTimeOffset.UtcNow,
                    CanDelete: false,
                    CanShare: false,
                    Description: "Shared, editable outputs from your workflows and runs shared with you."));
                return Results.Ok(catalog);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("ListOwnWorkspaces")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api workspaces";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapPost("/api/workspaces", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("CreateOwnWorkspace")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api workspaces";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPatch("/api/workspaces/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("RenameOwnWorkspace")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapDelete("/api/workspaces/{workspaceId}", (HttpContext context, IConfiguration config) =>
            OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite)
            ?? Results.Conflict(new { error = "Personal vault identity is fixed. Use the preferences or policy endpoint to change settings." }))
        .WithName("DeleteOwnWorkspace")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });
    }
}

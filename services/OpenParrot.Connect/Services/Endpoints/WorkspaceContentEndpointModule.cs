using Microsoft.AspNetCore.Mvc;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the workspace-content routes
/// (<c>/api/workspaces/{workspaceId}/entries|preview|search|files|folders|imports</c>).
/// Managed-vault routes resolve the current user's profile via <see cref="VaultHelpers"/>;
/// the synthetic Workflow Results workspace dispatches to Route using the authenticated user.
/// </summary>
internal sealed class WorkspaceContentEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/workspaces/{workspaceId}/entries", async (
            HttpContext httpContext,
            string workspaceId,
            string? path,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var listing = await workflowResults.ListDirectoryAsync(userId, path, cancellationToken);
                    return listing is null ? Results.NotFound() : Results.Ok(listing);
                }
                catch (WorkflowResultGatewayException ex)
                {
                    return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
                }
            }
            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.ListDirectoryAsync(profileResult.Profile!.UserId, workspaceId, path, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("ListWorkspaceEntries")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId entries";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapGet("/api/workspaces/{workspaceId}/download", async (
            HttpContext context, string workspaceId, string path, AgentSettingsGateway gateway,
            WorkspaceGateway workspaces, WorkflowResultGateway workflowResults, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesRead);
            if (denied is not null) return denied;
            try
            {
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                WorkspaceFileDownload? file;
                if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
                {
                    var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
                    if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    file = await workflowResults.DownloadAsync(userId, path, ct);
                }
                else
                {
                    var profile = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(context, workspaceId, gateway, config, ct);
                    if (profile.ErrorResult is not null) return profile.ErrorResult;
                    file = await workspaces.DownloadAsync(profile.Profile!.UserId, workspaceId, path, ct);
                }
                return file is null ? Results.NotFound() : Results.File(file.Bytes, "application/octet-stream", file.Name);
            }
            catch (WorkspaceAccessException ex) { return VaultHelpers.ToWorkspaceAccessResult(ex); }
            catch (WorkflowResultGatewayException ex) { return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message); }
        }).Produces<Stream>(200, "application/octet-stream").ProducesProblem(413).WithName("DownloadWorkspaceFile").WithOpenParrot(m => { m.Summary = "Download an original workspace file (up to 10 MiB)"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapGet("/api/workspaces/{workspaceId}/preview", async (
            HttpContext httpContext,
            string workspaceId,
            string path,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var preview = await workflowResults.PreviewAsync(userId, path, cancellationToken);
                    return preview is null ? Results.NotFound() : Results.Ok(preview);
                }
                catch (WorkflowResultGatewayException ex)
                {
                    return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
                }
            }
            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.PreviewAsync(profileResult.Profile!.UserId, workspaceId, path, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("PreviewWorkspaceFile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId preview";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapGet("/api/workspaces/{workspaceId}/search", async (
            HttpContext httpContext,
            string workspaceId,
            string query,
            string? path,
            int? maxResults,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await workflowResults.SearchAsync(userId, query, path, maxResults, cancellationToken)); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.SearchAsync(profileResult.Profile!.UserId, workspaceId, query, path, maxResults, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("SearchWorkspaceFiles")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId search";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapPut("/api/workspaces/{workspaceId}/files", async (
            HttpContext httpContext,
            string workspaceId,
            WorkspaceFileSaveRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await workflowResults.SaveAsync(userId, request, cancellationToken)); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.SaveAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("SaveWorkspaceFile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId files";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPost("/api/workspaces/{workspaceId}/files", async (
            HttpContext httpContext,
            string workspaceId,
            WorkspaceFileCreateRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await workflowResults.CreateFileAsync(userId, request, cancellationToken)); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.CreateFileAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("CreateWorkspaceFile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId files";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapGet("/api/workspaces/{workspaceId}/folders", async (
            HttpContext httpContext,
            string workspaceId,
            string? path,
            string? query,
            int? maxResults,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesRead);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try
                {
                    var folders = await workflowResults.ListFoldersAsync(userId, path ?? string.Empty, query, maxResults, cancellationToken);
                    return folders is null ? Results.NotFound() : Results.Ok(folders);
                }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.ListFoldersAsync(profileResult.Profile!.UserId, workspaceId, path, query, maxResults, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("ListWorkspaceFolders")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId folders";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead);
        });

        routes.MapPost("/api/workspaces/{workspaceId}/folders", async (
            HttpContext httpContext,
            string workspaceId,
            WorkspaceFolderCreateRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await workflowResults.CreateFolderAsync(userId, request, cancellationToken)); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.CreateFolderAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("CreateWorkspaceFolder")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId folders";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPost("/api/workspaces/{workspaceId}/entries/move", async (
            HttpContext httpContext,
            string workspaceId,
            WorkspaceEntryMoveRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await workflowResults.MoveAsync(userId, request, cancellationToken)); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.MoveAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("MoveWorkspaceEntry")
        .WithOpenParrot(m =>
        {
            m.Summary = "Post workspaceId entries move";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPatch("/api/workspaces/{workspaceId}/entries", async (
            HttpContext httpContext,
            string workspaceId,
            WorkspaceEntryRenameRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { return Results.Ok(await workflowResults.RenameAsync(userId, request, cancellationToken)); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.RenameAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("RenameWorkspaceEntry")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId entries";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapDelete("/api/workspaces/{workspaceId}/entries", async (
            HttpContext httpContext,
            string workspaceId,
            [FromBody] WorkspaceEntryDeleteRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            WorkflowResultGateway workflowResults,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
            {
                var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
                if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                try { await workflowResults.DeleteEntryAsync(userId, request, cancellationToken); return Results.NoContent(); }
                catch (WorkflowResultGatewayException ex) { return ToWorkflowResultGatewayResult(ex); }
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                await workspaces.DeleteEntryAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken);
                return Results.NoContent();
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("DeleteWorkspaceEntry")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId entries";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });

        routes.MapPost("/api/workspaces/{workspaceId}/imports/markdown", async (
            HttpContext httpContext,
            string workspaceId,
            WorkspaceMarkdownImportRequest request,
            AgentSettingsGateway gateway,
            WorkspaceGateway workspaces,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.WorkspacesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var profileResult = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(httpContext, workspaceId, gateway, config, cancellationToken);
            if (profileResult.ErrorResult is not null)
            {
                return profileResult.ErrorResult;
            }

            try
            {
                return Results.Ok(await workspaces.ImportMarkdownAsync(profileResult.Profile!.UserId, workspaceId, request, cancellationToken));
            }
            catch (WorkspaceAccessException ex)
            {
                return VaultHelpers.ToWorkspaceAccessResult(ex);
            }
        })
        .WithName("ImportWorkspaceMarkdownFile")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get workspaceId imports markdown";
            m.Tags = new List<string>
            {
                "{workspaceId}",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite);
        });
    }

    private static IResult ToWorkflowResultGatewayResult(WorkflowResultGatewayException ex)
        => ex.StatusCode switch
        {
            StatusCodes.Status400BadRequest => Results.BadRequest(new { error = ex.Message }),
            StatusCodes.Status403Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            StatusCodes.Status404NotFound => Results.NotFound(),
            StatusCodes.Status409Conflict => Results.Conflict(new { error = ex.Message }),
            _ => Results.Problem(statusCode: ex.StatusCode, detail: ex.Message)
        };
}

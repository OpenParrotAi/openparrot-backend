using Microsoft.AspNetCore.Mvc;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>Internal Route API used by Connect's shared, editable Workflow Results workspace.</summary>
internal sealed class WorkflowResultEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/workflow-results", async (HttpContext context, string userId, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            userId = ResolveUserId(context, userId);
            return denied ?? Results.Ok(await results.ListAsync(userId, ct));
        }).WithName("ListWorkflowResults").WithOpenParrot(m => { m.Summary = "List accessible workflow results"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapGet("/api/route/workflow-results/entries", async (HttpContext context, string userId, string? path, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            var listing = await results.ListDirectoryAsync(userId, path, ct);
            return listing is null ? Results.NotFound() : Results.Ok(listing);
        }).WithName("ListWorkflowResultEntries").WithOpenParrot(m => { m.Summary = "List workflow result workspace entries"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapGet("/api/route/workflow-results/download", async (HttpContext context, string userId, string path, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try
            {
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                var file = await results.DownloadAsync(userId, path, ct);
                return file is null ? Results.NotFound() : Results.File(file.Bytes, "application/octet-stream", file.Name);
            }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).Produces<Stream>(200, "application/octet-stream").ProducesProblem(413).WithName("DownloadWorkflowResultFile").WithOpenParrot(m => { m.Summary = "Download an original workflow result file (up to 10 MiB)"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapGet("/api/route/workflow-results/preview", async (HttpContext context, string userId, string path, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            var preview = await results.PreviewAsync(userId, path, ct);
            return preview is null ? Results.NotFound() : Results.Ok(preview);
        }).WithName("PreviewWorkflowResultFile").WithOpenParrot(m => { m.Summary = "Preview workflow result file"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapGet("/api/route/workflow-results/folders", async (HttpContext context, string userId, string path, string? query, int? maxResults, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { var folders = await results.ListFoldersAsync(userId, path, query, maxResults, ct); return folders is null ? Results.NotFound() : Results.Ok(folders); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("ListWorkflowResultFolders").WithOpenParrot(m => { m.Summary = "List workflow result folders"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapGet("/api/route/workflow-results/search", async (HttpContext context, string userId, string query, string? path, int? maxResults, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { return Results.Ok(await results.SearchAsync(userId, query, path, maxResults, ct)); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("SearchWorkflowResults").WithOpenParrot(m => { m.Summary = "Search workflow result files"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapPut("/api/route/workflow-results/files", async (HttpContext context, string userId, WorkspaceFileSaveRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { return Results.Ok(await results.SaveAsync(userId, request, ct)); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("SaveWorkflowResultFile").WithOpenParrot(m => { m.Summary = "Save workflow result file"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapPost("/api/route/workflow-results/files", async (HttpContext context, string userId, WorkspaceFileCreateRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { return Results.Ok(await results.CreateFileAsync(userId, request, ct)); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("CreateWorkflowResultFile").WithOpenParrot(m => { m.Summary = "Create workflow result file"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapPost("/api/route/workflow-results/folders", async (HttpContext context, string userId, WorkspaceFolderCreateRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { return Results.Ok(await results.CreateFolderAsync(userId, request, ct)); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("CreateWorkflowResultFolder").WithOpenParrot(m => { m.Summary = "Create workflow result folder"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapPatch("/api/route/workflow-results/entries", async (HttpContext context, string userId, WorkspaceEntryRenameRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { return Results.Ok(await results.RenameAsync(userId, request, ct)); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("RenameWorkflowResultEntry").WithOpenParrot(m => { m.Summary = "Rename workflow result entry"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapPost("/api/route/workflow-results/entries/move", async (HttpContext context, string userId, WorkspaceEntryMoveRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { return Results.Ok(await results.MoveAsync(userId, request, ct)); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("MoveWorkflowResultEntry").WithOpenParrot(m => { m.Summary = "Move workflow result entry"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapDelete("/api/route/workflow-results/entries", async (HttpContext context, string userId, [FromBody] WorkspaceEntryDeleteRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            userId = ResolveUserId(context, userId);
            try { await results.DeleteEntryAsync(userId, request, ct); return Results.NoContent(); }
            catch (WorkflowResultAccessException ex) { return ToAccessResult(ex); }
        }).WithName("DeleteWorkflowResultEntry").WithOpenParrot(m => { m.Summary = "Delete workflow result entry"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapGet("/api/route/workflow-results/{planId}/shares", async (HttpContext context, string planId, string ownerUserId, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: false);
            if (denied is not null) return denied;
            ownerUserId = ResolveUserId(context, ownerUserId);
            var shares = await results.ListSharesAsync(planId, ownerUserId, ct);
            return shares is null ? Results.NotFound() : Results.Ok(shares);
        }).WithName("ListWorkflowResultShares").WithOpenParrot(m => { m.Summary = "List workflow result shares"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapPost("/api/route/workflow-results/{planId}/shares", async (HttpContext context, string planId, WorkflowResultGrantRequest request, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            request = request with { OwnerUserId = ResolveUserId(context, request.OwnerUserId) };
            return await results.GrantAsync(planId, request.OwnerUserId, request.GranteeUserId, ct) ? Results.NoContent() : Results.NotFound();
        }).WithName("GrantWorkflowResultShare").WithOpenParrot(m => { m.Summary = "Grant workflow result access"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapDelete("/api/route/workflow-results/{planId}/shares/{granteeUserId}", async (HttpContext context, string planId, string granteeUserId, string ownerUserId, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            ownerUserId = ResolveUserId(context, ownerUserId);
            return await results.RevokeAsync(planId, ownerUserId, granteeUserId, ct) ? Results.NoContent() : Results.NotFound();
        }).WithName("RevokeWorkflowResultShare").WithOpenParrot(m => { m.Summary = "Revoke workflow result access"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapDelete("/api/route/workflow-results/{planId}", async (HttpContext context, string planId, string ownerUserId, IWorkflowResultStore results, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AuthorizeWorkspace(context, config, write: true);
            if (denied is not null) return denied;
            ownerUserId = ResolveUserId(context, ownerUserId);
            return await results.DeleteAsync(planId, ownerUserId, ct) ? Results.NoContent() : Results.NotFound();
        }).WithName("DeleteWorkflowResult").WithOpenParrot(m => { m.Summary = "Delete durable workflow result"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });
    }

    private static IResult ToAccessResult(WorkflowResultAccessException ex)
        => ex.StatusCode switch
        {
            StatusCodes.Status400BadRequest => Results.BadRequest(new { error = ex.Message, code = ex.Code }),
            StatusCodes.Status403Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            StatusCodes.Status404NotFound => Results.NotFound(),
            StatusCodes.Status409Conflict => Results.Conflict(new { error = ex.Message, code = ex.Code }),
            _ => Results.Problem(statusCode: ex.StatusCode, detail: ex.Message)
        };

    private static IResult? AuthorizeWorkspace(HttpContext context, IConfiguration config, bool write)
        => OpenParrotSecurity.AuthorizeGatewayCapability(
            context,
            config,
            write ? OpenParrotCapabilities.WorkspacesWrite : OpenParrotCapabilities.WorkspacesRead);

    private static string ResolveUserId(HttpContext context, string requestedUserId)
    {
        var principal = OpenParrotPrincipal.From(context);
        return principal?.Kind == OpenParrotPrincipalKind.User
            && !principal.IsAdmin
            && !string.IsNullOrWhiteSpace(principal.UserId)
                ? principal.UserId
                : requestedUserId;
    }
}

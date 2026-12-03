using Microsoft.AspNetCore.Mvc;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class ProjectEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string root = "/api/settings/users/{userId}/projects";
        routes.MapPost(root + "/changed", async (string userId, [FromServices] ProjectStore s, CancellationToken ct) => { await s.ChangedAsync(userId, ct); return Results.NoContent(); })
            .RequireSettingsCapability(OpenParrotCapabilities.ProjectsWrite, allowedInternalServices: [OpenParrotServicePrincipals.Workspace])
            .WithName("ProjectFilesChanged").WithOpenParrot(m => { m.Summary = "Queue indexing after a vault mutation"; m.Internal = true; m.RequiredScopes.Add(OpenParrotCapabilities.ProjectsWrite); m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Workspace); });
        Map(routes.MapGet(root + "/by-source", async (string userId, string path, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.MembershipAsync(userId, path, ct))), "ProjectsForSource");
        Map(routes.MapGet(root, async (string userId, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.ListAsync(userId, ct))), "ListProjects");
        Map(routes.MapGet(root + "/{id}", async (string userId, string id, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(ProjectStore.Record(await s.OwnedAsync(userId, id, ct)))), "GetProject");
        Map(routes.MapGet(root + "/{id}/folder", async (HttpContext ctx, string userId, string id, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.FolderStatusAsync(userId, id, IsUserOperation(ctx), ct))).Produces<ProjectFolderStatus>(), "GetProjectFolder");
        Map(routes.MapPost(root, async (string userId, ProjectWrite body, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.SaveAsync(userId, null, body, ct))), "CreateProject", true);
        Map(routes.MapPut(root + "/{id}", async (string userId, string id, ProjectWrite body, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.SaveAsync(userId, id, body, ct))), "UpdateProject", true);
        Map(routes.MapPost(root + "/{id}/sources", async (string userId, string id, ProjectSourceWrite body, [FromServices] ProjectStore s, CancellationToken ct) => { await s.LinkAsync(userId, id, body.Path, false, ct); return Results.NoContent(); }), "LinkProjectSource", true);
        Map(routes.MapPost(root + "/{id}/sources/assign", async (HttpContext ctx, string userId, string id, ProjectSourceAssign body, [FromServices] ProjectStore s, CancellationToken ct) =>
        {
            if (!IsUserOperation(ctx)) return Results.StatusCode(403);
            return Results.Ok(await s.AssignSourceAsync(userId, id, body, ct));
        }).Produces<ProjectSourceAssignment>(), "AssignProjectSource", true, connectOnly: true);
        Map(routes.MapDelete(root + "/{id}/sources", async (string userId, string id, string path, [FromServices] ProjectStore s, CancellationToken ct) => { await s.LinkAsync(userId, id, path, true, ct); return Results.NoContent(); }), "UnlinkProjectSource", true);
        Map(routes.MapGet(root + "/{id}/sources", async (HttpContext ctx, string userId, string id, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok((await s.FilesAsync(await s.OwnedAsync(userId, id, ct), ct, userOperation: IsUserOperation(ctx))).Files.Select(x => new ProjectSourceRecord(x.Path, x.Status, x.Version)))), "ListProjectSources");
        Map(routes.MapPost(root + "/{id}/search", async (HttpContext ctx, string userId, string id, ProjectSearchRequest body, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.SearchAsync(userId, id, body, ct, IsUserOperation(ctx)))), "SearchProject");
        Map(routes.MapPost(root + "/{id}/notes", async (HttpContext ctx, string userId, string id, ProjectNoteWrite body, [FromServices] ProjectStore s, CancellationToken ct) =>
        {
            var p = await s.OwnedAsync(userId, id, ct);
            var result = await s.FilesAsync(p, ct, note: body, userOperation: IsUserOperation(ctx));
            await s.ReindexAsync(userId, id, ct);
            return Results.Ok(result);
        }), "SaveProjectNote", true);
        Map(routes.MapPost(root + "/{id}/provision", async (HttpContext ctx, string userId, string id, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.FilesAsync(await s.OwnedAsync(userId, id, ct), ct, provision: true, userOperation: IsUserOperation(ctx)))), "ProvisionProjectFolder", true);
        Map(routes.MapGet(root + "/{id}/index", async (string userId, string id, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.StatusAsync(userId, id, ct))), "GetProjectIndex");
        Map(routes.MapPost(root + "/{id}/index", async (string userId, string id, [FromServices] ProjectStore s, CancellationToken ct) => { await s.ReindexAsync(userId, id, ct); return Results.Accepted(); }), "ReindexProject", true);
        Map(routes.MapGet("/api/settings/project-embeddings", async ([FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.EmbeddingAsync(ct))), "GetProjectEmbeddings", embedding: true);
        Map(routes.MapPut("/api/settings/project-embeddings", async (ProjectEmbeddingConfiguration body, [FromServices] ProjectStore s, CancellationToken ct) => Results.Ok(await s.SaveEmbeddingAsync(body, ct))), "SetProjectEmbeddings", true, true);
        Map(routes.MapPost("/api/settings/project-embeddings/test", async ([FromServices] ProjectStore s, CancellationToken ct) =>
        {
            var result = await s.EmbedAsync(["Project embedding connection test."], true, ct);
            var document = await s.EmbedAsync(["A project document.", "Ein Projektdokument."], false, ct);
            return result is null || document is null || result.Generation != document.Generation || document.Vectors.Any(v => v.Length != result.Vectors[0].Length)
                ? Results.Problem(statusCode: 503, detail: "Local embedding model unavailable or inconsistent dimensions.")
                : Results.Ok(new { dimensions = result.Vectors[0].Length, result.Generation });
        }), "TestProjectEmbeddings", true, true);
    }
    private static bool IsUserOperation(HttpContext ctx) => OpenParrotPrincipal.From(ctx) is { Kind: OpenParrotPrincipalKind.Internal, PrincipalName: OpenParrotServicePrincipals.Connect };
    private static void Map(RouteHandlerBuilder route, string name, bool write = false, bool embedding = false, bool connectOnly = false)
    {
        var capability = write ? OpenParrotCapabilities.ProjectsWrite : OpenParrotCapabilities.ProjectsRead;
        var services = new List<string> { OpenParrotServicePrincipals.Connect };
        if (!embedding && !connectOnly) services.Add(OpenParrotServicePrincipals.Route);
        if (embedding && !write) services.Add(OpenParrotServicePrincipals.Egress);
        route.RequireSettingsCapability(capability, allowedInternalServices: services.ToArray());
        route.AddEndpointFilter(async (context, next) =>
        {
            if (OpenParrotPrincipal.From(context.HttpContext)?.Kind != OpenParrotPrincipalKind.Internal) return Results.StatusCode(403);
            try { return await next(context); }
            catch (BadHttpRequestException ex) when (ex.Message is
                "The Personal Vault folder is unavailable or access was denied."
                or "The project folder conflicts with existing storage. Resolve the conflict before preparing the folder."
                or "The backend does not support project folder status. Update the backend before preparing folders."
                or "The project folder path is occupied by a file."
                or "No available project folder name.")
            {
                return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
            }
        });
        route.WithName(name).WithOpenParrot(m =>
        {
            m.Summary = name; m.Internal = true;
            m.RequiredScopes.Add(capability); m.AllowedInternalServices = services;
        });
    }
}

using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class WorkspacePicturesEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string root = "/api/workspaces/{workspaceId}/pictures";
        foreach (var (method, suffix, name) in new[] {
            ("GET", "", "List"), ("GET", "/tags", "Tags"), ("GET", "/{fileName}", "Read"),
            ("POST", "", "Upload"), ("PUT", "/{fileName}/tags", "UpdateTags"), ("DELETE", "/{fileName}", "Delete") })
        {
            var scope = method == "GET" ? OpenParrotCapabilities.WorkspacesRead : OpenParrotCapabilities.WorkspacesWrite;
            var endpoint = routes.MapMethods(root + suffix, [method], async (HttpContext context, string workspaceId,
                AgentSettingsGateway gateway, WorkspaceGateway workspaces, IConfiguration config, CancellationToken ct) =>
            {
                var auth = OpenParrotSecurity.Authorize(context, config, scope);
                if (auth is not null) return auth;
                var resolved = await VaultHelpers.ResolveOwnWorkspaceProfileAsync(context, workspaceId, gateway, config, ct);
                if (resolved.ErrorResult is not null) return resolved.ErrorResult;
                var profile = resolved.Profile!;
                if (!profile.IsRuntimePersonalVault) return Results.Forbid();
                var fileName = context.Request.RouteValues["fileName"]?.ToString() ?? "";
                try
                {
                    switch (name)
                    {
                        case "List":
                            if (!int.TryParse(context.Request.Query["offset"].FirstOrDefault() ?? "0", out var offset)
                                || !int.TryParse(context.Request.Query["limit"].FirstOrDefault() ?? "24", out var limit)) return Results.BadRequest();
                            return Results.Ok(await workspaces.PicturesAsync(profile.UserId, workspaceId, context.Request.Query["query"], context.Request.Query["tag"].Select(t => t ?? "").ToArray(), offset, limit, ct));
                        case "Tags": return Results.Ok(await workspaces.PictureTagsAsync(profile.UserId, workspaceId, ct));
                        case "Read":
                            var content = await workspaces.ReadPictureAsync(profile.UserId, workspaceId, fileName, ct);
                            context.Response.Headers.CacheControl = "private, no-store";
                            context.Response.Headers.XContentTypeOptions = "nosniff";
                            return Results.File(content.Bytes, content.ContentType);
                        case "Upload":
                            var upload = await context.Request.ReadFromJsonAsync<WorkspacePictureUpload>(ct);
                            if (upload is null || upload.FileName is null || upload.Base64Data is null) return Results.BadRequest();
                            if (upload.Base64Data.Length > 28_000_000) return Results.StatusCode(413);
                            return Results.Ok(await workspaces.UploadPictureAsync(profile.UserId, workspaceId, upload, ct));
                        case "UpdateTags":
                            var tags = await context.Request.ReadFromJsonAsync<WorkspacePictureTags>(ct);
                            return tags is null ? Results.BadRequest() : Results.Ok(await workspaces.UpdatePictureTagsAsync(profile.UserId, workspaceId, fileName, tags, ct));
                        default:
                            await workspaces.DeletePictureAsync(profile.UserId, workspaceId, fileName, ct);
                            return Results.NoContent();
                    }
                }
                catch (WorkspaceAccessException ex) { return VaultHelpers.ToWorkspaceAccessResult(ex); }
            }).WithName("WorkspacePictures" + name).WithOpenParrot(m => {
                m.Summary = name + " Personal Vault pictures";
                m.Tags.Add("Workspace pictures");
                m.RequiredScopes.Add(scope);
            });
            if (method == "POST") endpoint.WithMetadata(new WorkspacePictureUploadRequestLimit());
        }
    }
}

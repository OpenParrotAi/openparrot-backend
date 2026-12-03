using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using Microsoft.AspNetCore.Http.Features;
using OpenParrot.Shared.Filesystem;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Workspace.Services;

internal static class WorkspacePictureEndpoints
{
    public static void MapPictures(this WebApplication app)
    {
        const string root = "/api/workspace/users/{userId}/workspaces/{workspaceId:guid}/pictures";
        foreach (var (method, suffix, name) in new[] {
            ("GET", "", "List"), ("GET", "/tags", "Tags"), ("GET", "/{fileName}", "Read"),
            ("POST", "", "Upload"), ("PUT", "/{fileName}/tags", "UpdateTags"), ("DELETE", "/{fileName}", "Delete") })
        {
            var write = method != "GET";
            app.MapMethods(root + suffix, [method], async (HttpContext context, string userId, Guid workspaceId,
                WorkspaceMetadataClient metadata, WorkspaceFileService files, CancellationToken ct) =>
            {
                var denied = await WorkspaceCallerPolicy.AuthorizeAsync(context, userId, workspaceId, ct);
                if (denied is not null) return denied;
                var profile = await metadata.GetAsync(userId, workspaceId, ct);
                if (profile is null) return Results.NotFound();
                var id = workspaceId.ToString("D");
                var fileName = context.Request.RouteValues["fileName"]?.ToString() ?? "";
                try
                {
                    switch (name)
                    {
                        case "List":
                            if (!int.TryParse(context.Request.Query["offset"].FirstOrDefault() ?? "0", out var offset)
                                || !int.TryParse(context.Request.Query["limit"].FirstOrDefault() ?? "24", out var limit)) return Results.BadRequest();
                            return Results.Ok(files.ListPictures(profile, id, context.Request.Query["query"], context.Request.Query["tag"].Select(t => t ?? "").ToArray(), offset, limit));
                        case "Tags": return Results.Ok(files.PictureTags(profile, id));
                        case "Read":
                            var content = files.ReadPictureContent(profile, id, fileName);
                            context.Response.Headers.CacheControl = "private, no-store";
                            context.Response.Headers.XContentTypeOptions = "nosniff";
                            return Results.File(content.Bytes, content.ContentType);
                        case "Upload":
                            if (context.Request.ContentLength > WorkspacePictureUploadRequestLimit.Bytes) return Results.StatusCode(413);
                            var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                            if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = WorkspacePictureUploadRequestLimit.Bytes;
                            var upload = await context.Request.ReadFromJsonAsync<WorkspacePictureUpload>(ct);
                            if (upload is null || upload.FileName is null || upload.Base64Data is null) return Results.BadRequest();
                            files.CheckPictureUpload(profile, id);
                            var image = WorkspacePictureProcessor.Process(upload);
                            return Results.Ok(files.StorePicture(profile, id, upload.FileName, image.Bytes, image.ContentType, image.Width, image.Height, upload.Tags));
                        case "UpdateTags":
                            var tags = await context.Request.ReadFromJsonAsync<WorkspacePictureTags>(ct);
                            return tags is null ? Results.BadRequest() : Results.Ok(files.UpdatePictureTags(profile, id, fileName, tags));
                        default:
                            files.DeletePicture(profile, id, fileName);
                            return Results.NoContent();
                    }
                }
                catch (RootedFileSystemException ex)
                {
                    var failure = WorkspaceFileService.ToWorkspaceAccessException(ex);
                    return Results.Problem(statusCode: failure.StatusCode, detail: failure.Message);
                }
                catch (WorkspaceAccessException ex) { return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message); }
            }).WithName("ManagedPictures" + name).WithOpenParrot(m => {
                m.Summary = name + " managed Personal Vault pictures";
                m.RequiredScopes.Add(write ? OpenParrotCapabilities.WorkspaceStorageWrite : OpenParrotCapabilities.WorkspaceStorageRead);
            });
        }
    }
}

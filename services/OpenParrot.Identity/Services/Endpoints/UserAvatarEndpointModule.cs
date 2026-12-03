using OpenParrot.Identity.Services;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

/// <summary>
/// Owns the user-avatar routes:
/// <list type="bullet">
///   <item><c>GET    /api/identity/users/{userId}/avatar</c></item>
///   <item><c>PUT    /api/identity/users/{userId}/avatar</c></item>
///   <item><c>DELETE /api/identity/users/{userId}/avatar</c></item>
/// </list>
/// The upload handler delegates to <see cref="AvatarProcessor"/> for the
/// crop + resize + re-encode pipeline.
/// </summary>
internal sealed class UserAvatarEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/users/{userId}/avatar", async (
            string userId,
            UserStore users,
            CancellationToken ct) =>
        {
            var avatar = await users.GetAvatarAsync(userId, ct);
            return avatar is null ? Results.NotFound() : Results.File(avatar.Content, avatar.ContentType, enableRangeProcessing: false);
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityRead)
        .WithName("GetUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get a user's avatar (100x100 PNG/JPEG/GIF)";
            m.Description = "Returns the raw avatar bytes. Avatars are server-side cropped and resized to 100x100 on upload.";
            m.Tags = new List<string> { "users", "avatar" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });

        routes.MapPut("/api/identity/users/{userId}/avatar", async (
            HttpContext http,
            string userId,
            UserStore users,
            CancellationToken ct) =>
        {
            if (!http.Request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "Avatar upload must use multipart/form-data." });
            }

            var form = await http.Request.ReadFormAsync(ct);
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
                var crop = AvatarCrop.FromForm(form);
                await using var stream = file.OpenReadStream();
                var processed = await AvatarProcessor.ProcessAsync(stream, file.ContentType, crop, ct);
                var updated = await users.UpsertAvatarAsync(userId, processed.ContentType, processed.Content, ct);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("UpsertUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Upload/replace a user's avatar";
            m.Description = "multipart/form-data. Form parts: `avatar` (the image file, <=8 MB), " +
                            "optional `cropX`/`cropY`/`cropSize` integers for square cropping before resize. " +
                            "Server resizes the result to 100x100. Animated uploads use only the first frame; GIF inputs are stored as PNG.";
            m.Tags = new List<string> { "users", "avatar" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });

        routes.MapDelete("/api/identity/users/{userId}/avatar", async (
            string userId,
            UserStore users,
            CancellationToken ct) =>
        {
            return await users.DeleteAvatarAsync(userId, ct) ? Results.NoContent() : Results.NotFound();
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityWrite)
        .WithName("DeleteUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete a user's avatar";
            m.Description = "Returns 204 on success, 404 if the user had no avatar.";
            m.Tags = new List<string> { "users", "avatar" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityWrite);
        });
    }
}

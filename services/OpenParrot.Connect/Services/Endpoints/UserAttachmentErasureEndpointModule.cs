using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class UserAttachmentErasureEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/internal/user-attachment-erasure", async (HttpContext http,
            UserAttachmentErasureRequest request, AttachmentRetentionPruner files, CancellationToken ct) =>
        {
            var caller = OpenParrotPrincipal.From(http);
            if (caller?.Kind != OpenParrotPrincipalKind.Internal || caller.PrincipalName != OpenParrotServicePrincipals.Identity)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.IsNullOrWhiteSpace(request.UserId) || request.StorageKeys is null) return Results.BadRequest();
            await files.EraseUserFilesAsync(request, ct);
            return Results.Ok(new UserErasureDispatchResponse(true));
        })
        .RequireScope(OpenParrotCapabilities.UserAttachmentsErase)
        .WithName("EraseUserAttachments")
        .WithOpenParrot(m =>
        {
            m.Summary = "Erase captured user attachments after owner references have been removed";
            m.Internal = true;
            m.Tags = ["internal-erasure"];
            m.RequiredScopes.Add(OpenParrotCapabilities.UserAttachmentsErase);
        });
    }
}

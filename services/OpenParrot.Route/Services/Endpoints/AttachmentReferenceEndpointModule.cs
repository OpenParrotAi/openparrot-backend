using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

internal sealed class AttachmentReferenceEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/internal/attachment-references", async (
            HttpContext context,
            string? cursor,
            int? limit,
            RouteQueue queue,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var denied = AuthorizeConnect(context, config);
            return denied ?? Results.Ok(await queue.GetAttachmentReferencesAsync(cursor, limit, config, cancellationToken));
        })
        .WithName("GetRouteAttachmentReferences")
        .Produces<OpenParrot.Shared.Contracts.AttachmentReferencePage>()
        .MarkOpenParrotInternal();
    }

    private static IResult? AuthorizeConnect(HttpContext context, IConfiguration config)
    {
        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.AttachmentReferencesRead);
        if (result is not null) return result;
        var principal = OpenParrotPrincipal.From(context);
        return principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
    }
}

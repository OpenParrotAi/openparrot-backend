using OpenParrot.Shared.Security;

namespace OpenParrot.Workspace.Services;

internal static class WorkspaceCallerPolicy
{
    public static IResult? AuthorizeProjectFiles(HttpContext context)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.Internal)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.Settings, StringComparison.OrdinalIgnoreCase))
            return null;

        return string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                context.RequestServices.GetRequiredService<IConfiguration>(),
                context.RequestServices.GetService<IHostEnvironment>())
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    public static IResult? AuthorizeStaging(HttpContext context, string userId, Guid workspaceId)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind == OpenParrotPrincipalKind.User)
        {
            return principal.IsDelegated
                && string.Equals(principal.AuthorizedParty, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                && principal.Resources.Contains($"user:{userId}", StringComparer.Ordinal)
                && principal.Resources.Contains($"workspace:{workspaceId:D}", StringComparer.OrdinalIgnoreCase)
                    ? null
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var environment = context.RequestServices.GetService<IHostEnvironment>();
        return principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                configuration,
                environment)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    public static async Task<IResult?> AuthorizeAsync(
        HttpContext context,
        string userId,
        Guid workspaceId,
        CancellationToken cancellationToken,
        bool requireRunAuthority = false)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind == OpenParrotPrincipalKind.User)
        {
            if (!principal.IsDelegated
                || !string.Equals(principal.AuthorizedParty, OpenParrotServicePrincipals.Connect, StringComparison.OrdinalIgnoreCase)
                || !principal.Resources.Contains($"user:{userId}", StringComparer.Ordinal)
                || !principal.Resources.Contains($"workspace:{workspaceId:D}", StringComparer.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            return null;
        }

        var legacyDevelopmentCaller = principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                context.RequestServices.GetRequiredService<IConfiguration>(),
                context.RequestServices.GetService<IHostEnvironment>());
        if (legacyDevelopmentCaller && !requireRunAuthority)
        {
            // Without the internal mesh, Connect's authenticated workspace gateway
            // uses the shared development key. Content endpoints therefore follow
            // the same narrowly gated fallback as staging publication. Vault tools
            // are Route operations and continue through run and agent verification.
            return null;
        }
        if (principal?.Kind != OpenParrotPrincipalKind.Internal
            || (!string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.Route, StringComparison.OrdinalIgnoreCase)
                && !legacyDevelopmentCaller))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!context.Request.Query.TryGetValue("runId", out var runId)
            || !context.Request.Query.TryGetValue("agentId", out var agentId)
            || string.IsNullOrWhiteSpace(runId)
            || string.IsNullOrWhiteSpace(agentId))
        {
            return Results.BadRequest(new { error = "runId and agentId are required for Route workspace access." });
        }
        var runAuthority = context.RequestServices.GetRequiredService<SessionRunAuthorityClient>();
        if (!await runAuthority.VerifyAsync(runId.ToString(), userId, agentId.ToString(), cancellationToken))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var metadata = context.RequestServices.GetRequiredService<WorkspaceMetadataClient>();
        return await metadata.VerifyRouteAssignmentAsync(userId, workspaceId, agentId.ToString(), cancellationToken,
            requireWrite: !requireRunAuthority && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            ? null
            : Results.StatusCode(StatusCodes.Status403Forbidden);
    }
}

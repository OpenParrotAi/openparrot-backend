using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Vault / workspace profile resolution helpers used by the vault and
/// workspace endpoints. Translates the legacy <see cref="UserVaultProfile"/>
/// shape into the newer <see cref="UserWorkspaceProfile"/> and maps
/// <see cref="WorkspaceAccessException"/> to typed <see cref="IResult"/>s.
/// </summary>
internal static class VaultHelpers
{
    public static async Task<(UserVaultProfile? Profile, IResult? ErrorResult)> ResolveOwnVaultWorkspaceProfileAsync(
        HttpContext httpContext,
        AgentSettingsGateway gateway,
        IConfiguration config,
        CancellationToken cancellationToken)
    {
        var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return (null, Results.StatusCode(StatusCodes.Status403Forbidden));
        }

        try
        {
            var profile = await gateway.GetUserVaultProfileAsync(userId, cancellationToken);
            if (profile is null || !profile.Enabled || !profile.IsRuntimePersonalVault)
            {
                return (null, Results.NotFound());
            }

            return (profile, null);
        }
        catch (AgentConfigurationValidationException ex)
        {
            return (null, Results.BadRequest(new { error = ex.Message }));
        }
    }

    public static async Task<(UserVaultProfile? Profile, IResult? ErrorResult)> ResolveOwnWorkspaceProfileAsync(
        HttpContext httpContext,
        string workspaceId,
        AgentSettingsGateway gateway,
        IConfiguration config,
        CancellationToken cancellationToken)
    {
        if (string.Equals(workspaceId, "workflow-results", StringComparison.Ordinal))
        {
            // The virtual workspace is handled by the Route adapter. Generic workspace routes
            // must not fall through to a user-vault lookup.
            return (null, Results.StatusCode(StatusCodes.Status403Forbidden));
        }
        var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return (null, Results.StatusCode(StatusCodes.Status403Forbidden));
        }

        try
        {
            var profile = await gateway.GetUserWorkspaceProfileAsync(userId, workspaceId, cancellationToken);
            if (profile is null || !profile.Enabled || !profile.IsRuntimePersonalVault)
            {
                return (null, Results.NotFound());
            }

            return (ToLegacyVaultProfile(profile), null);
        }
        catch (AgentConfigurationValidationException ex)
        {
            return (null, Results.BadRequest(new { error = ex.Message }));
        }
    }

    public static UserVaultProfile ToLegacyVaultProfile(UserWorkspaceProfile profile) =>
        new(
            profile.UserId,
            profile.WorkspaceId,
            profile.DisplayName,
            profile.IsRuntimePersonalVault,
            profile.Enabled,
            profile.AccessMode,
            profile.InstructionsMarkdown,
            profile.DefaultInboxFolder,
            profile.TemplatesFolder,
            profile.AllowedWriteFolders,
            profile.DeniedFolders,
            profile.LinkStyle,
            profile.ConflictPolicy,
            profile.UpdatedAt,
            profile.AgentAccessMode);

    public static IResult ToWorkspaceAccessResult(WorkspaceAccessException ex) =>
        ex.StatusCode switch
        {
            StatusCodes.Status400BadRequest => Results.BadRequest(new { error = ex.Message }),
            StatusCodes.Status403Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            StatusCodes.Status409Conflict => Results.Conflict(new { error = ex.Message }),
            StatusCodes.Status404NotFound => Results.NotFound(),
            _ => Results.Problem(statusCode: ex.StatusCode, detail: ex.Message)
        };
}

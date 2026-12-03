using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Principal-based authorization helpers used by the settings and
/// vault endpoints. Resolves the effective user id from the request and
/// enforces user-scoping for non-admin callers.
/// </summary>
internal static class PrincipalHelpers
{
    /// <summary>
    /// Returns the user id of the authenticated end-user, or <c>null</c>
    /// when the caller is not a user-kind principal or has no user id.
    /// </summary>
    public static string? ResolveCurrentPrincipalUserId(HttpContext httpContext)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        return principal?.Kind is OpenParrotPrincipalKind.User or OpenParrotPrincipalKind.Client
            && !string.IsNullOrWhiteSpace(principal.UserId)
            ? principal.UserId
            : null;
    }

    /// <summary>
    /// Resolves the user id whose memory should be accessed. For
    /// non-admin user principals this is always the caller's own id; for
    /// admin / internal principals it falls back to the
    /// <c>?userId=</c> query parameter when <paramref name="allowOverride"/>
    /// is <c>true</c>.
    /// </summary>
    public static string? ResolveMemoryUserId(HttpContext httpContext, bool allowOverride)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.Client)
        {
            return string.IsNullOrWhiteSpace(principal.UserId) ? null : principal.UserId;
        }

        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            return string.IsNullOrWhiteSpace(principal.UserId) ? null : principal.UserId;
        }

        if (allowOverride)
        {
            var queryUserId = httpContext.Request.Query["userId"].ToString();
            if (!string.IsNullOrWhiteSpace(queryUserId))
            {
                return queryUserId;
            }
        }

        if (principal?.Kind is OpenParrotPrincipalKind.User or OpenParrotPrincipalKind.Client
            && !string.IsNullOrWhiteSpace(principal.UserId))
        {
            return principal.UserId;
        }

        return null;
    }

    /// <summary>
    /// Resolves the effective user id for tasks / notifications. Admin
    /// callers may override via the supplied <paramref name="requestedUserId"/>
    /// parameter; non-admin user callers are always scoped to themselves.
    /// Mirrors the legacy <c>ResolveEffectiveTaskUserId</c> helper in
    /// <c>Program.cs</c>.
    /// </summary>
    public static string? ResolveEffectiveTaskUserId(OpenParrotPrincipal? principal, string? requestedUserId)
    {
        if (principal?.Kind == OpenParrotPrincipalKind.Client && !string.IsNullOrWhiteSpace(principal.UserId))
        {
            return principal.UserId;
        }

        if (principal?.Kind == OpenParrotPrincipalKind.User && !string.IsNullOrWhiteSpace(principal.UserId))
        {
            return principal.IsAdmin
                ? (string.IsNullOrWhiteSpace(requestedUserId) ? principal.UserId : requestedUserId)
                : principal.UserId;
        }

        return requestedUserId?.Trim() ?? string.Empty;
    }

    /// <summary>
    /// Enforces that a non-admin user principal can only target their own
    /// <paramref name="userId"/>. Admin and non-user principals bypass the
    /// check.
    /// </summary>
    public static IResult? EnsureUserScopedSettingsAccess(HttpContext httpContext, string userId)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.Client)
        {
            return OpenParrotSecurity.ClientCanActForUser(principal, userId)
                ? null
                : Results.Forbid();
        }

        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return null;
        }

        return string.Equals(principal.UserId, userId, StringComparison.Ordinal)
            ? null
            : Results.Forbid();
    }
}

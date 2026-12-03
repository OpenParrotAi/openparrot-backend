using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Session.Services.Helpers;

/// <summary>
/// Resolves the effective user id for an inbound request, matching the
/// Connect-side <see cref="OpenParrotPrincipal"/> semantics. For User
/// principals the caller is always the target; for admin / internal
/// callers the explicit <c>userId</c> query parameter is required.
/// </summary>
internal static class SessionPrincipalHelpers
{
    /// <summary>
    /// Resolves the user id for the request, returning a typed
    /// <see cref="IResult"/> error if the principal / query do not yield a
    /// usable id. Returns the effective id in <c>UserId</c>.
    /// </summary>
    public static ScopedUserIdResolution ResolveScopedUserId(HttpContext httpContext, string? requestedUserId)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User)
        {
            if (string.IsNullOrWhiteSpace(principal.UserId))
            {
                return new ScopedUserIdResolution(null, Results.BadRequest("userId is required."));
            }

            return new ScopedUserIdResolution(principal.UserId, null);
        }

        if (string.IsNullOrWhiteSpace(requestedUserId))
        {
            return new ScopedUserIdResolution(null, Results.BadRequest("userId is required."));
        }

        return new ScopedUserIdResolution(requestedUserId, null);
    }
}

/// <summary>Result of <see cref="SessionPrincipalHelpers.ResolveScopedUserId"/>.</summary>
internal readonly record struct ScopedUserIdResolution(string? UserId, IResult? ErrorResult);

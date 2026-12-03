using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

internal static class AdminAuthorizationHelpers
{
    public static IResult? Authorize(HttpContext context, IConfiguration config, string requiredScope)
    {
        var denied = OpenParrotSecurity.Authorize(context, config, requiredScope);
        if (denied is not null)
        {
            return denied;
        }

        var principal = OpenParrotPrincipal.From(context);
        return principal is null
            || principal.Kind != OpenParrotPrincipalKind.User
            || !principal.IsAdmin
                ? Results.StatusCode(StatusCodes.Status403Forbidden)
                : null;
    }
}

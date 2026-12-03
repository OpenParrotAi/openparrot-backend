using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

internal static class ConnectAuthorizationHelpers
{
    /// <summary>
    /// Client-facing resource operations use resource capabilities for every
    /// principal type; blanket Settings scopes are never accepted here.
    /// </summary>
    public static IResult? AuthorizePublic(
        HttpContext context,
        IConfiguration config,
        string userCapability)
        => OpenParrotSecurity.Authorize(context, config, userCapability);
}

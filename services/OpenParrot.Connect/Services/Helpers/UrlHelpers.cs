namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Resolves upstream service base URLs from the <c>OpenParrot:*BaseUrl</c>
/// config keys with sensible localhost defaults for development. Kept as
/// pure static helpers in Phase A. Phase E will replace these with an
/// <c>IOptions&lt;ConnectOptions&gt;</c> binding.
/// </summary>
internal static class UrlHelpers
{
    public static string ResolveIdentityBaseUrl(IConfiguration config) =>
        (config["OpenParrot:IdentityBaseUrl"] ?? "http://localhost:5095").TrimEnd('/');

    public static string ResolveSettingsBaseUrl(IConfiguration config) =>
        (config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094").TrimEnd('/');

    public static string ResolveSessionBaseUrl(IConfiguration config) =>
        (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');

    public static string ResolveRouteBaseUrl(IConfiguration config) =>
        (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
}

using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services.Helpers;

/// <summary>Internal-service-call probe for runtime-scoped routes.</summary>
internal static class SettingsInternalServiceHelpers
{
    /// <summary>Returns <c>true</c> when the caller is the internal mTLS principal.</summary>
    public static bool IsInternalServiceCall(HttpContext httpContext) =>
        OpenParrotPrincipal.From(httpContext)?.Kind == OpenParrotPrincipalKind.Internal;

    public static bool IsNamedServiceCall(HttpContext httpContext, string serviceName)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        return principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, serviceName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLegacyDevelopmentBootstrapCall(HttpContext httpContext)
    {
        var principal = OpenParrotPrincipal.From(httpContext);
        return principal?.Kind == OpenParrotPrincipalKind.Internal
            && string.Equals(principal.PrincipalName, "internal", StringComparison.OrdinalIgnoreCase);
    }
}

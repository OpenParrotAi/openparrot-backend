using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Security;

/// <summary>
/// Runtime-resolved caller information after <see cref="OpenParrotSecurity.Authorize"/> succeeds.
/// Available via <c>HttpContext.Items[OpenParrotPrincipal.ItemKey]</c>.
/// </summary>
public sealed class OpenParrotPrincipal
{
    public const string ItemKey = "OpenParrot.Principal";

    public OpenParrotPrincipal(
        OpenParrotPrincipalKind kind,
        string principalName,
        string scopes,
        string? userId,
        UserRole? role,
        string? authorizedParty = null,
        string? targetAudience = null,
        IReadOnlyList<string>? resources = null)
    {
        Kind = kind;
        PrincipalName = principalName;
        Scopes = scopes;
        UserId = userId;
        Role = role;
        AuthorizedParty = authorizedParty;
        TargetAudience = targetAudience;
        Resources = resources ?? [];
    }

    public OpenParrotPrincipalKind Kind { get; }
    public string PrincipalName { get; }
    public string Scopes { get; }
    public string? UserId { get; }
    public UserRole? Role { get; }
    public string? AuthorizedParty { get; }
    public string? TargetAudience { get; }
    public IReadOnlyList<string> Resources { get; }

    public bool IsAdmin => Role == UserRole.Admin;
    public bool IsDelegated => !string.IsNullOrWhiteSpace(AuthorizedParty);

    public static OpenParrotPrincipal? From(HttpContext? httpContext)
    {
        if (httpContext is null)
        {
            return null;
        }
        return httpContext.Items.TryGetValue(ItemKey, out var value) ? value as OpenParrotPrincipal : null;
    }

    public static OpenParrotPrincipal? From(ClaimsPrincipal? user)
    {
        if (user?.Identity is null)
        {
            return null;
        }
        var kindClaim = user.FindFirst(OpenParrotJwt.ClaimPrincipalKind)?.Value;
        if (!Enum.TryParse<OpenParrotPrincipalKind>(kindClaim, true, out var kind))
        {
            return null;
        }
        var name = user.FindFirst("principal")?.Value ?? string.Empty;
        var scopes = user.FindFirst("scopes")?.Value ?? string.Empty;
        var userId = user.FindFirst(OpenParrotJwt.ClaimUserId)?.Value;
        UserRole? role = null;
        var roleClaim = user.FindFirst(OpenParrotJwt.ClaimRole)?.Value;
        if (!string.IsNullOrEmpty(roleClaim) && Enum.TryParse<UserRole>(roleClaim, true, out var parsedRole))
        {
            role = parsedRole;
        }
        var authorizedParty = user.FindFirst(OpenParrotJwt.ClaimAuthorizedParty)?.Value;
        var audience = user.FindFirst(OpenParrotJwt.ClaimTargetAudience)?.Value;
        var resources = user.FindAll(OpenParrotJwt.ClaimResource).Select(claim => claim.Value).ToArray();
        if (kind == OpenParrotPrincipalKind.Delegated)
        {
            kind = OpenParrotPrincipalKind.User;
        }
        return new OpenParrotPrincipal(kind, name, scopes, userId, role, authorizedParty, audience, resources);
    }
}

public enum OpenParrotPrincipalKind
{
    Client,
    Internal,
    User,
    Delegated
}

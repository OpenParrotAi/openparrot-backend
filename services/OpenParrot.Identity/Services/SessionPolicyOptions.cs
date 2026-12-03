using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Identity.Services;

public sealed record SessionLifetimePolicy(
    int AccessTokenLifetimeSeconds,
    int IdleTimeoutSeconds,
    int AbsoluteLifetimeSeconds);

public sealed class SessionPolicyOptions
{
    public required SessionLifetimePolicy Admin { get; init; }
    public required SessionLifetimePolicy EndUserApp { get; init; }

    public SessionLifetimePolicy Resolve(UserRole role) =>
        role == UserRole.Admin ? Admin : EndUserApp;

    public SessionLifetimePolicy Resolve(SessionPolicyKind policy) =>
        policy == SessionPolicyKind.Admin ? Admin : EndUserApp;

    public static SessionPolicyOptions Load(IConfiguration config)
    {
        const string admin = "OpenParrot:Identity:SessionPolicies:Admin:";
        const string endUser = "OpenParrot:Identity:SessionPolicies:EndUserApp:";
        var options = new SessionPolicyOptions
        {
            Admin = new SessionLifetimePolicy(
                OpenParrotPolicyConfiguration.RequiredInt32(config, $"{admin}AccessTokenLifetimeSeconds", 1, 31_536_000),
                OpenParrotPolicyConfiguration.RequiredInt32(config, $"{admin}IdleTimeoutSeconds", 1, 31_536_000),
                OpenParrotPolicyConfiguration.RequiredInt32(config, $"{admin}AbsoluteLifetimeSeconds", 1, 31_536_000)),
            EndUserApp = new SessionLifetimePolicy(
                OpenParrotPolicyConfiguration.RequiredInt32(config, $"{endUser}AccessTokenLifetimeSeconds", 1, 31_536_000),
                OpenParrotPolicyConfiguration.RequiredInt32(config, $"{endUser}IdleTimeoutSeconds", 1, 31_536_000),
                OpenParrotPolicyConfiguration.RequiredInt32(config, $"{endUser}AbsoluteLifetimeSeconds", 1, 31_536_000))
        };

        Validate(nameof(Admin), options.Admin);
        Validate(nameof(EndUserApp), options.EndUserApp);
        return options;
    }

    private static void Validate(string name, SessionLifetimePolicy policy)
    {
        if (policy.AccessTokenLifetimeSeconds > policy.IdleTimeoutSeconds
            || policy.IdleTimeoutSeconds > policy.AbsoluteLifetimeSeconds)
        {
            throw new InvalidOperationException(
                $"OpenParrot:Identity:SessionPolicies:{name} must satisfy access <= idle <= absolute.");
        }
    }
}

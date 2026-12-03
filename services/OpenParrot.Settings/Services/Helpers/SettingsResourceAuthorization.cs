using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services.Helpers;

internal static class SettingsResourceAuthorization
{
    public static async Task<bool> CanAccessEmailAccountAsync(
        HttpContext context,
        SettingsStore store,
        string accountId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(principal.UserId))
        {
            return false;
        }

        var account = await store.GetEmailAccountAsync(accountId, cancellationToken);
        return account is not null
            && !string.IsNullOrWhiteSpace(account.OwnerUserId)
            && string.Equals(account.OwnerUserId, principal.UserId, StringComparison.Ordinal);
    }

    public static async Task<bool> CanReadAgentAsync(
        HttpContext context,
        SettingsStore store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(principal.UserId))
        {
            return false;
        }

        var agent = await store.GetAgentAsync(agentId, cancellationToken);
        return agent is not null
            && (string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal)
                || await store.GetAgentForUserAsync(principal.UserId, agentId, cancellationToken) is not null);
    }

    public static async Task<bool> CanWriteAgentAsync(
        HttpContext context,
        SettingsStore store,
        string agentId,
        CancellationToken cancellationToken)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.User || principal.IsAdmin)
        {
            return true;
        }

        var agent = await store.GetAgentAsync(agentId, cancellationToken);
        return agent is not null
            && !string.IsNullOrWhiteSpace(principal.UserId)
            && string.Equals(agent.OwnerUserId, principal.UserId, StringComparison.Ordinal);
    }
}

using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.Email;

public interface IEmailAccountResolver
{
    AgentEmailAccountSummary ResolveForAgent(string agentId, string? explicitAccountId);
}

public sealed class EmailAccountResolver : IEmailAccountResolver
{
    private readonly RouteSettingsClient _settingsClient;

    public EmailAccountResolver(RouteSettingsClient settingsClient)
    {
        _settingsClient = settingsClient;
    }

    public AgentEmailAccountSummary ResolveForAgent(string agentId, string? explicitAccountId)
    {
        string accountId;
        AgentEmailAccountSummary? summary = null;
        if (!string.IsNullOrWhiteSpace(explicitAccountId))
        {
            accountId = explicitAccountId!.Trim();
            summary = _settingsClient.ListAgentEmailAccounts(agentId)
                .FirstOrDefault(x => string.Equals(x.AccountId, accountId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            var routed = _settingsClient.ListAgentEmailAccounts(agentId);
            var enabled = routed.Where(x => x.HasEnabledRule && x.AccountEnabled).ToArray();
            if (enabled.Length == 0)
            {
                if (routed.Count == 0)
                {
                    throw EmailConfiguration(
                        "email_account_not_routed",
                        "No email account is routed to this agent. Configure an enabled email account and routing rule in Settings.");
                }

                throw EmailConfiguration(
                    "email_routing_inactive",
                    "Email routing is configured for this agent but is not active. Enable the account and routing rule in Settings.");
            }
            if (enabled.Length > 1)
            {
                throw new ToolUsageException(
                    "email_account_ambiguous",
                    ToolExecutionFailureKind.InvalidArguments,
                    "Multiple email accounts are routed to this agent; accountId is required.",
                    argumentPath: "accountId",
                    recoveryHint: "Retry with the intended routed accountId.");
            }
            summary = enabled[0];
            accountId = enabled[0].AccountId;
        }

        if (summary is null)
        {
            throw new ToolUsageException(
                "email_account_unavailable",
                ToolExecutionFailureKind.InvalidResource,
                "The requested email account is unavailable to this agent.",
                argumentPath: "accountId",
                recoveryHint: "Use another routed accountId, or omit accountId when exactly one account is routed.");
        }
        if (!summary.AccountEnabled)
        {
            throw EmailConfiguration("email_account_disabled", "The routed email account is disabled. Enable it in Settings.");
        }
        if (!summary.HasEnabledRule)
        {
            throw EmailConfiguration("email_routing_inactive", "The email account has no enabled routing rule for this agent.");
        }
        return summary;
    }

    private static ToolTerminalException EmailConfiguration(string code, string message) => new(
        code,
        ToolExecutionFailureKind.Configuration,
        message);
}

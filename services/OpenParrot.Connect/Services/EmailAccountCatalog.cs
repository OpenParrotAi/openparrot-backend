using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

public sealed class EmailAccountCatalog(AgentSettingsGateway settingsGateway)
{
    public Task<EmailAccountSettingsRecord?> GetAccountAsync(string accountId, CancellationToken cancellationToken)
        => settingsGateway.GetEmailAccountAsync(accountId, cancellationToken);
}

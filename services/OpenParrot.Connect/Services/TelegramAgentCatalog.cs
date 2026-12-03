using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

public sealed record TelegramAgentBinding(
    string AgentId,
    string? ChannelId,
    IReadOnlyDictionary<long, string> AllowedChatUsers,
    bool PollingEnabled,
    string ParseMode
)
{
    public string? ResolveUserId(long chatId)
    {
        return AllowedChatUsers.TryGetValue(chatId, out var userId) ? userId : null;
    }
}

public sealed class TelegramAgentCatalog(AgentSettingsGateway settingsGateway)
{
    public async Task<TelegramAgentBinding?> GetAsync(string agentId, CancellationToken cancellationToken)
    {
        var channel = (await settingsGateway.ListTelegramChannelsAsync(cancellationToken))
            .FirstOrDefault(x => string.Equals(x.AssignedAgentId, agentId, StringComparison.OrdinalIgnoreCase));
        return ToBinding(channel);
    }

    public async Task<TelegramAgentBinding?> GetChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        return ToBinding(await settingsGateway.GetTelegramChannelAsync(channelId, cancellationToken));
    }

    public async Task<IReadOnlyList<TelegramAgentBinding>> ListEnabledAsync(CancellationToken cancellationToken)
    {
        return (await settingsGateway.ListTelegramChannelsAsync(cancellationToken))
            .Select(ToBinding).Where(x => x is not null).Cast<TelegramAgentBinding>().ToArray();
    }

    private static TelegramAgentBinding? ToBinding(TelegramChannelSettingsRecord? runtimeBinding)
    {
        if (runtimeBinding is not { Enabled: true })
        {
            return null;
        }

        var allowedChatUsers = (runtimeBinding.AllowedUsers ?? [])
            .Where(row => row.ChatId != 0 && !string.IsNullOrWhiteSpace(row.UserId))
            .GroupBy(row => row.ChatId)
            .ToDictionary(group => group.Key, group => group.First().UserId);

        return new TelegramAgentBinding(
            AgentId: runtimeBinding.AssignedAgentId ?? string.Empty,
            ChannelId: runtimeBinding.ChannelId,
            AllowedChatUsers: allowedChatUsers,
            PollingEnabled: runtimeBinding.PollingEnabled,
            ParseMode: runtimeBinding.ParseMode ?? string.Empty);
    }
}

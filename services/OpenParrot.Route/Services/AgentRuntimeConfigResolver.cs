using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Tools;

namespace OpenParrot.Route.Services;

public sealed record AgentTelegramRuntimeConfig(
    bool Enabled,
    string? BotToken,
    string? BotTokenSecretRef,
    IReadOnlyList<long> AllowedChatIds,
    bool PollingEnabled,
    string ParseMode
)
{
    public static AgentTelegramRuntimeConfig Disabled { get; } = new(false, null, null, [], false, "Markdown");
}

public sealed record AgentRuntimeConfig(
    LlmProviderKind Provider,
    string Model,
    IReadOnlyList<string> ToolAllowlist,
    int MaxToolIterations,
    IReadOnlyList<string> AllowedToolRiskLevels,
    AgentTelegramRuntimeConfig? Telegram = null
)
{
    public LlmProviderKind? SecondaryProvider { get; init; }
    public string? SecondaryModel { get; init; }
    public string? DisplayName { get; init; }
    public IReadOnlyList<string> SkillAllowlist { get; init; } = [];
    public IReadOnlyList<string> DelegationAllowlist { get; init; } = [];
    public IReadOnlyList<DelegationTargetSummary> DelegationTargets { get; init; } = [];
    public string? GlobalInstructions { get; init; }
    public string? AgentMarkdown { get; init; }
}

public sealed class AgentRuntimeConfigResolver(IConfiguration config, ILogger<AgentRuntimeConfigResolver> logger, RouteSettingsClient settingsClient)
{
    public AgentRuntimeConfigResolver(IConfiguration config, ILogger<AgentRuntimeConfigResolver> logger)
        : this(config, logger, new RouteSettingsClient(new ConfigurationBuilder().Build(), new DisabledHttpClientFactory(), NullLogger<RouteSettingsClient>.Instance))
    {
    }

    public AgentRuntimeConfig Resolve(string agentId)
    {
        var defaultProvider = LlmProviderKind.OpenAI;
        var defaultModel = "gpt-4o-mini";
        var defaultToolAllowlist = NormalizeToolAllowlist(
            config[$"OpenParrot:Agents:{agentId}:ToolAllowlist"]?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var defaultMaxToolIterations = ParseMaxToolIterations(config[$"OpenParrot:Agents:{agentId}:MaxToolIterations"]);
        var defaultAllowedToolRiskLevels = NormalizeValues(
            config[$"OpenParrot:Agents:{agentId}:AllowedToolRiskLevels"]?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var defaultSkillAllowlist = NormalizeValues(
            config[$"OpenParrot:Agents:{agentId}:SkillAllowlist"]?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var defaultDelegationAllowlist = NormalizeValues(
            config[$"OpenParrot:Agents:{agentId}:DelegationAllowlist"]?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

        if (settingsClient.IsEnabled)
        {
            var runtime = settingsClient.GetRuntime(agentId);
            if (runtime is not null)
            {
                return ResolveFromSettings(runtime, defaultModel, defaultToolAllowlist, defaultMaxToolIterations, defaultAllowedToolRiskLevels, defaultSkillAllowlist, defaultDelegationAllowlist);
            }

            logger.LogWarning("No Settings-backed runtime snapshot was available for agent {AgentId}; Route is no longer reading local agent files as a fallback.", agentId);
        }

        return new AgentRuntimeConfig(defaultProvider, defaultModel, defaultToolAllowlist, defaultMaxToolIterations, defaultAllowedToolRiskLevels, ResolveTelegramRuntimeConfig(agentId))
        {
            DisplayName = agentId,
            SkillAllowlist = defaultSkillAllowlist,
            DelegationAllowlist = defaultDelegationAllowlist,
            DelegationTargets = ResolveDelegationTargets(defaultDelegationAllowlist, [])
        };
    }

    public IReadOnlyList<string> ResolveEffectiveToolAllowlist(string agentId, IEnumerable<string> candidateNames)
    {
        var agentConfig = Resolve(agentId);
        return ToolAllowlistPattern.Expand(agentConfig.ToolAllowlist, candidateNames);
    }

    private AgentRuntimeConfig ResolveFromSettings(
        AgentRuntimeSettingsDocument runtime,
        string defaultModel,
        IReadOnlyList<string> defaultToolAllowlist,
        int defaultMaxToolIterations,
        IReadOnlyList<string> defaultAllowedToolRiskLevels,
        IReadOnlyList<string> defaultSkillAllowlist,
        IReadOnlyList<string> defaultDelegationAllowlist)
    {
        var agent = runtime.Agent;
        var provider = agent.Provider;
        var model = string.IsNullOrWhiteSpace(agent.Model) ? defaultModel : agent.Model;
        var toolAllowlist = NormalizeToolAllowlist(agent.ToolAllowlist) switch
        {
            { Count: > 0 } allowlist => allowlist,
            _ => defaultToolAllowlist
        };
        var maxToolIterations = agent.MaxToolIterations is > 0 ? agent.MaxToolIterations.Value : defaultMaxToolIterations;
        var allowedToolRiskLevels = NormalizeValues(agent.AllowedToolRiskLevels) switch
        {
            { Count: > 0 } values => values,
            _ => defaultAllowedToolRiskLevels
        };
        var skillAllowlist = NormalizeValues(agent.SkillAllowlist) switch
        {
            { Count: > 0 } values => values,
            _ => defaultSkillAllowlist
        };
        var delegationAllowlist = NormalizeValues(agent.DelegationAllowlist) switch
        {
            { Count: > 0 } values => values,
            _ => defaultDelegationAllowlist
        };
        return new AgentRuntimeConfig(provider, model, toolAllowlist, maxToolIterations, allowedToolRiskLevels, ResolveTelegramRuntimeConfig(agent.AgentId))
        {
            SecondaryProvider = agent.SecondaryProvider,
            SecondaryModel = agent.SecondaryModel,
            DisplayName = NormalizeNullable(agent.DisplayName) ?? agent.AgentId,
            SkillAllowlist = skillAllowlist,
            DelegationAllowlist = delegationAllowlist,
            DelegationTargets = ResolveDelegationTargets(delegationAllowlist, runtime.DelegationTargets),
            GlobalInstructions = NormalizeNullable(runtime.Workspace.GlobalInstructions),
            AgentMarkdown = NormalizeNullable(runtime.MarkdownDocument?.ContentText)
        };
    }

    private static IReadOnlyList<DelegationTargetSummary> ResolveDelegationTargets(
        IReadOnlyList<string> delegationAllowlist,
        IEnumerable<DelegationTargetSummary>? candidates)
    {
        var allowedIds = delegationAllowlist.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetsById = new Dictionary<string, DelegationTargetSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates ?? [])
        {
            if (string.IsNullOrWhiteSpace(candidate.AgentId)
                || !allowedIds.Contains(candidate.AgentId)
                || targetsById.ContainsKey(candidate.AgentId))
            {
                continue;
            }

            var agentId = candidate.AgentId.Trim();
            targetsById[agentId] = new DelegationTargetSummary(
                agentId,
                string.IsNullOrWhiteSpace(candidate.DisplayName) ? agentId : candidate.DisplayName.Trim(),
                string.IsNullOrWhiteSpace(candidate.Description) ? "Description unavailable." : candidate.Description.Trim());
        }

        return delegationAllowlist
            .Select(agentId => targetsById.TryGetValue(agentId, out var target)
                ? target
                : new DelegationTargetSummary(agentId, agentId, "Description unavailable."))
            .ToArray();
    }

    private static IReadOnlyList<string> NormalizeToolAllowlist(IEnumerable<string>? values)
    {
        return NormalizeValues(values);
    }

    private static IReadOnlyList<string> NormalizeValues(IEnumerable<string>? values)
    {
        return values?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
            ?? [];
    }

    private static int ParseMaxToolIterations(string? raw)
    {
        if (int.TryParse(raw, out var parsed) && parsed > 0)
        {
            return parsed;
        }

        return 4;
    }

    private static bool ParseBool(string? raw)
    {
        return bool.TryParse(raw, out var parsed) && parsed;
    }

    private static string? NormalizeNullable(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static IReadOnlyList<long> ParseAllowedChatIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return NormalizeAllowedChatIds(raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => long.TryParse(value, out var chatId) ? chatId : 0));
    }

    private static IReadOnlyList<long> NormalizeAllowedChatIds(IEnumerable<long>? values)
    {
        return values?
            .Where(value => value > 0)
            .Distinct()
            .OrderBy(value => value)
            .ToArray()
            ?? [];
    }

    private AgentTelegramRuntimeConfig? ResolveTelegramRuntimeConfig(string agentId)
    {
        var binding = settingsClient.GetTelegramRuntimeBinding(agentId);
        if (binding is not { Enabled: true })
        {
            return null;
        }

        return new AgentTelegramRuntimeConfig(
            Enabled: true,
            BotToken: null,
            BotTokenSecretRef: null,
            AllowedChatIds: NormalizeAllowedChatIds((binding.AllowedUsers ?? []).Select(x => x.ChatId)),
            PollingEnabled: binding.PollingEnabled,
            ParseMode: NormalizeNullable(binding.ParseMode) ?? "Markdown");
    }
}

file sealed class DisabledHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new DisabledHttpMessageHandler(), disposeHandler: true);
}

file sealed class DisabledHttpMessageHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}

using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

public sealed record BlockedTool(
    string ToolName,
    string Reason,
    string? RiskLevel = null,
    IReadOnlyList<ChannelKind>? AllowedChannels = null
);

public sealed record ToolPolicyEvaluation(
    IReadOnlyList<ToolDefinition> AllowedTools,
    IReadOnlyList<BlockedTool> BlockedTools
);

public interface IToolPolicyService
{
    ToolPolicyEvaluation EvaluateTools(string agentId, ChannelKind channel, AgentRuntimeConfig agentConfig, IReadOnlyList<ToolDefinition> tools);
    BlockedTool? EvaluateTool(string agentId, ChannelKind channel, AgentRuntimeConfig agentConfig, ToolDefinition tool);
}

public sealed class ToolPolicyService(IConfiguration config) : IToolPolicyService
{
    public ToolPolicyEvaluation EvaluateTools(string agentId, ChannelKind channel, AgentRuntimeConfig agentConfig, IReadOnlyList<ToolDefinition> tools)
    {
        var allowedTools = new List<ToolDefinition>();
        var blockedTools = new List<BlockedTool>();

        foreach (var tool in tools)
        {
            var blocked = EvaluateTool(agentId, channel, agentConfig, tool);
            if (blocked is null)
            {
                allowedTools.Add(tool);
            }
            else
            {
                blockedTools.Add(blocked);
            }
        }

        return new ToolPolicyEvaluation(allowedTools, blockedTools);
    }

    public BlockedTool? EvaluateTool(string agentId, ChannelKind channel, AgentRuntimeConfig agentConfig, ToolDefinition tool)
    {
        if (tool.AllowedAgents is { Count: > 0 }
            && !tool.AllowedAgents.Contains(agentId, StringComparer.OrdinalIgnoreCase))
        {
            return new BlockedTool(tool.Name, "Tool is not permitted for this agent.", NormalizeRiskLevel(tool.RiskLevel));
        }

        if (tool.AllowedChannels is { Count: > 0 }
            && !tool.AllowedChannels.Contains(channel))
        {
            return new BlockedTool(tool.Name, $"Tool is blocked for channel '{channel}'.", NormalizeRiskLevel(tool.RiskLevel), AllowedChannels: tool.AllowedChannels);
        }

        var normalizedRiskLevel = NormalizeRiskLevel(tool.RiskLevel);
        if (normalizedRiskLevel is null)
        {
            return null;
        }

        var channelAllowedRiskLevels = ResolveAllowedRiskLevelsForChannel(channel);
        if (channelAllowedRiskLevels is not null
            && !channelAllowedRiskLevels.Contains(normalizedRiskLevel))
        {
            return new BlockedTool(tool.Name, $"Tool risk level '{normalizedRiskLevel}' is blocked for channel '{channel}'.", normalizedRiskLevel);
        }

        if (agentConfig.AllowedToolRiskLevels.Count > 0
            && !agentConfig.AllowedToolRiskLevels.Contains(normalizedRiskLevel, StringComparer.OrdinalIgnoreCase))
        {
            return new BlockedTool(tool.Name, $"Tool risk level '{normalizedRiskLevel}' is not allowed for agent '{agentId}'.", normalizedRiskLevel);
        }

        if (tool.Command is not null)
        {
            var normalizedRunner = NormalizeRunner(tool.Command.Runner);
            var channelAllowedRunners = ResolveAllowedRunnersForChannel(channel);
            if (channelAllowedRunners is not null
                && !channelAllowedRunners.Contains(normalizedRunner))
            {
                return new BlockedTool(tool.Name, $"Tool runner '{normalizedRunner}' is blocked for channel '{channel}'.", normalizedRiskLevel);
            }

            if (normalizedRiskLevel is not null)
            {
                var riskAllowedRunners = ResolveAllowedRunnersForRiskLevel(normalizedRiskLevel);
                if (riskAllowedRunners is not null
                    && !riskAllowedRunners.Contains(normalizedRunner))
                {
                    return new BlockedTool(tool.Name, $"Tool runner '{normalizedRunner}' is blocked for risk level '{normalizedRiskLevel}'.", normalizedRiskLevel);
                }
            }
        }

        return null;
    }

    private HashSet<string>? ResolveAllowedRiskLevelsForChannel(ChannelKind channel)
    {
        var configured = config[$"OpenParrot:Tools:Policy:Channels:{channel}:AllowedRiskLevels"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeRiskLevel)
                .Where(level => level is not null)
                .Cast<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return channel switch
        {
            // Telegram historically defaulted to low-only, which silently hid medium/high-risk
            // tools (e.g. email_send, email_fetch) even when explicitly allowlisted on the agent.
            // We now default to allowing all risk levels; the agent's own Tool allowlist and the
            // per-tool confirmation gates remain the authoritative controls. Operators can still
            // lock this down via OpenParrot:Tools:Policy:Channels:Telegram:AllowedRiskLevels.
            _ => null
        };
    }

    private HashSet<string>? ResolveAllowedRunnersForChannel(ChannelKind channel)
    {
        return ResolveAllowedRunners($"OpenParrot:Tools:Policy:Channels:{channel}:AllowedRunners");
    }

    private HashSet<string>? ResolveAllowedRunnersForRiskLevel(string riskLevel)
    {
        return ResolveAllowedRunners($"OpenParrot:Tools:Policy:RiskLevels:{riskLevel}:AllowedRunners");
    }

    private HashSet<string>? ResolveAllowedRunners(string configKey)
    {
        var configured = config[configKey];
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        return configured
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeRunner)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string? NormalizeRiskLevel(string? riskLevel)
    {
        return string.IsNullOrWhiteSpace(riskLevel)
            ? null
            : riskLevel.Trim().ToLowerInvariant();
    }

    private static string NormalizeRunner(string? runner)
    {
        if (string.IsNullOrWhiteSpace(runner)
            || string.Equals(runner, "exec", StringComparison.OrdinalIgnoreCase))
        {
            return "exec";
        }

        return runner.Trim().ToLowerInvariant();
    }
}
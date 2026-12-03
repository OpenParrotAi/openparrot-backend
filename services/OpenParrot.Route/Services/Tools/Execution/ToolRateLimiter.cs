using System.Collections.Concurrent;
using OpenParrot.Route.Services.Tools.Contracts;

namespace OpenParrot.Route.Services.Tools.Execution;

/// <summary>
/// Per-scope (agent+tool or channel+tool) rate limiter.
/// Owns the per-scope last-execution timestamp; returns a non-null error message
/// when the configured minimum interval has not yet elapsed.
/// </summary>
public sealed class ToolRateLimiter : IToolRateLimiter
{
    private readonly IConfiguration _config;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastExecutionTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _rateLimitGate = new();

    public ToolRateLimiter(IConfiguration config)
    {
        _config = config;
    }

    public string? TryReserve(ToolExecutionRequest request)
    {
        lock (_rateLimitGate)
        {
            var now = DateTimeOffset.UtcNow;
            var reservations = new List<string>();

            foreach (var policy in ResolveExecutionLimitPolicies(request, "MinIntervalSeconds"))
            {
                if (!int.TryParse(policy.Value, out var seconds) || seconds <= 0)
                {
                    continue;
                }

                if (_lastExecutionTimes.TryGetValue(policy.ScopeKey, out var lastExecution)
                    && now - lastExecution < TimeSpan.FromSeconds(seconds))
                {
                    return $"Tool '{request.ToolName}' is rate-limited for {policy.ScopeLabel}.";
                }

                reservations.Add(policy.ScopeKey);
            }

            foreach (var scopeKey in reservations)
            {
                _lastExecutionTimes[scopeKey] = now;
            }

            return null;
        }
    }

    private IEnumerable<ExecutionLimitPolicy> ResolveExecutionLimitPolicies(ToolExecutionRequest request, string settingName)
    {
        var agentValue = _config[$"OpenParrot:Tools:Policy:Agents:{request.AgentId}:Tools:{request.ToolName}:{settingName}"];
        if (!string.IsNullOrWhiteSpace(agentValue))
        {
            yield return new ExecutionLimitPolicy(
                ScopeKey: $"agent:{request.AgentId}:tool:{request.ToolName}:{settingName}".ToLowerInvariant(),
                ScopeLabel: $"agent '{request.AgentId}'",
                Value: agentValue);
        }

        var channelValue = _config[$"OpenParrot:Tools:Policy:Channels:{request.Channel}:Tools:{request.ToolName}:{settingName}"];
        if (!string.IsNullOrWhiteSpace(channelValue))
        {
            yield return new ExecutionLimitPolicy(
                ScopeKey: $"channel:{request.Channel}:tool:{request.ToolName}:{settingName}".ToLowerInvariant(),
                ScopeLabel: $"channel '{request.Channel}'",
                Value: channelValue);
        }
    }

    private sealed record ExecutionLimitPolicy(string ScopeKey, string ScopeLabel, string Value);
}

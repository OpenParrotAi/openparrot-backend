using System.Collections.Concurrent;
using OpenParrot.Route.Services.Tools.Contracts;

namespace OpenParrot.Route.Services.Tools.Execution;

/// <summary>
/// Per-scope (agent+tool or channel+tool) concurrency limiter.
/// Owns the per-scope active execution count and exposes a <see cref="ToolLeaseResult"/>
/// that releases the slot on <c>Dispose</c>.
/// </summary>
public sealed class ToolConcurrencyLimiter : IToolConcurrencyLimiter
{
    private readonly IConfiguration _config;
    private readonly ConcurrentDictionary<string, int> _activeExecutionCounts = new(StringComparer.OrdinalIgnoreCase);

    public ToolConcurrencyLimiter(IConfiguration config)
    {
        _config = config;
    }

    public ToolLeaseResult TryAcquire(ToolExecutionRequest request)
    {
        var leases = new List<ExecutionSlotLease>();

        foreach (var policy in ResolveExecutionLimitPolicies(request, "MaxConcurrentExecutions"))
        {
            if (!int.TryParse(policy.Value, out var limit) || limit <= 0)
            {
                continue;
            }

            var current = _activeExecutionCounts.AddOrUpdate(policy.ScopeKey, 1, static (_, existing) => existing + 1);
            if (current > limit)
            {
                ReleaseLease(policy.ScopeKey);
                foreach (var lease in leases)
                {
                    lease.Dispose();
                }

                return ToolLeaseResult.Failed($"Tool '{request.ToolName}' exceeded the execution limit for {policy.ScopeLabel}.");
            }

            leases.Add(new ExecutionSlotLease(this, policy.ScopeKey));
        }

        return ToolLeaseResult.Acquired(new ConcurrencyLeaseSet(leases));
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

    private void ReleaseLease(string scopeKey)
    {
        while (true)
        {
            if (!_activeExecutionCounts.TryGetValue(scopeKey, out var current))
            {
                return;
            }

            if (current <= 1)
            {
                if (_activeExecutionCounts.TryRemove(scopeKey, out _))
                {
                    return;
                }

                continue;
            }

            if (_activeExecutionCounts.TryUpdate(scopeKey, current - 1, current))
            {
                return;
            }
        }
    }

    private sealed record ExecutionLimitPolicy(string ScopeKey, string ScopeLabel, string Value);

    private sealed class ConcurrencyLeaseSet : IDisposable
    {
        public ConcurrencyLeaseSet(IReadOnlyList<ExecutionSlotLease> leases)
        {
            Leases = leases;
        }

        private IReadOnlyList<ExecutionSlotLease> Leases { get; }

        public void Dispose()
        {
            foreach (var lease in Leases)
            {
                lease.Dispose();
            }
        }
    }

    private sealed class ExecutionSlotLease : IDisposable
    {
        private readonly ToolConcurrencyLimiter _owner;
        private readonly string _scopeKey;
        private int _disposed;

        public ExecutionSlotLease(ToolConcurrencyLimiter owner, string scopeKey)
        {
            _owner = owner;
            _scopeKey = scopeKey;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            _owner.ReleaseLease(_scopeKey);
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;

namespace OpenParrot.Connect.Services;

public static class ConnectIngressRateLimitPolicies
{
    public const string InteractiveAgentRequest = "InteractiveAgentRequest";
    public const string TelegramInboundChat = "TelegramInboundChat";
    public const string TaskDispatch = "TaskDispatch";
    public const string TelegramOutboundChat = "TelegramOutboundChat";
    public const string EmailOutboundAccount = "EmailOutboundAccount";
    public const string TelegramChatAction = "TelegramChatAction";
    public const string TelegramPollingChat = "TelegramPollingChat";
    public const string EmailPollingMailboxSender = "EmailPollingMailboxSender";
}

public sealed record ConnectIngressRateLimitPolicy(int BurstLimit, int BurstWindowSeconds, int SustainedLimit, int SustainedWindowSeconds)
{
    public bool Enabled => BurstLimit > 0 && BurstWindowSeconds > 0 && SustainedLimit > 0 && SustainedWindowSeconds > 0;
}

public sealed record ConnectIngressRateLimitLease(
    bool IsAllowed,
    string PolicyName,
    string PartitionKind,
    string Channel,
    string PartitionFingerprint,
    TimeSpan RetryAfter)
{
    public static ConnectIngressRateLimitLease Allowed(string policyName, string partitionKind, string channel, string partitionFingerprint)
        => new(true, policyName, partitionKind, channel, partitionFingerprint, TimeSpan.Zero);
}

public sealed class ConnectIngressRateLimiter(IConfiguration configuration, ILogger<ConnectIngressRateLimiter> logger, TimeProvider? timeProvider = null)
{
    private static readonly Meter Meter = new("OpenParrot.Connect.IngressRateLimiter", "1.0.0");
    private static readonly Counter<long> AllowedCounter = Meter.CreateCounter<long>("openparrot.connect.ingress_rate_limit.allowed");
    private static readonly Counter<long> RejectedCounter = Meter.CreateCounter<long>("openparrot.connect.ingress_rate_limit.rejected");

    private static readonly IReadOnlyDictionary<string, ConnectIngressRateLimitPolicy> DefaultPolicies =
        new Dictionary<string, ConnectIngressRateLimitPolicy>(StringComparer.Ordinal)
        {
            [ConnectIngressRateLimitPolicies.InteractiveAgentRequest] = new(4, 10, 24, 60),
            [ConnectIngressRateLimitPolicies.TelegramInboundChat] = new(3, 10, 18, 60),
            [ConnectIngressRateLimitPolicies.TaskDispatch] = new(2, 10, 12, 60),
            [ConnectIngressRateLimitPolicies.TelegramOutboundChat] = new(8, 10, 40, 60),
            [ConnectIngressRateLimitPolicies.EmailOutboundAccount] = new(6, 10, 30, 60),
            [ConnectIngressRateLimitPolicies.TelegramChatAction] = new(4, 10, 20, 60),
            [ConnectIngressRateLimitPolicies.TelegramPollingChat] = new(3, 10, 18, 60),
            [ConnectIngressRateLimitPolicies.EmailPollingMailboxSender] = new(2, 30, 20, 300)
        };

    private readonly Dictionary<string, PartitionWindowState> states = new(StringComparer.Ordinal);
    private readonly object admissionGate = new();
    private readonly int maximumPartitions = Math.Clamp(configuration.GetValue<int?>("OpenParrot:Connect:IngressRateLimits:MaximumPartitions") ?? 10000, 1, 100000);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private DateTimeOffset nextSweep;
    public int PartitionCount { get { lock (admissionGate) return states.Count; } }
    private readonly IReadOnlyDictionary<string, ConnectIngressRateLimitPolicy> policies = BuildPolicies(configuration);

    public ConnectIngressRateLimitLease Acquire(string policyName, string partitionKey, string partitionKind, string channel)
    {
        if (string.IsNullOrWhiteSpace(policyName) || string.IsNullOrWhiteSpace(partitionKey))
        {
            return ConnectIngressRateLimitLease.Allowed(policyName, partitionKind, channel, "na");
        }

        if (!policies.TryGetValue(policyName, out var policy) || !policy.Enabled)
        {
            return ConnectIngressRateLimitLease.Allowed(policyName, partitionKind, channel, ComputeFingerprint(partitionKey));
        }

        var fingerprint = ComputeFingerprint(partitionKey);
        var now = clock.GetUtcNow();
        ConnectIngressRateLimitLease lease;
        lock (admissionGate)
        {
            // Full digests bound key storage without merging unrelated partitions into rate buckets.
            var key = $"{policyName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey)))}";
            if (now >= nextSweep)
            {
                foreach (var expired in states.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray()) states.Remove(expired);
                nextSweep = now.AddSeconds(60);
            }
            if (!states.TryGetValue(key, out var state))
            {
                if (states.Count >= maximumPartitions)
                    lease = new(false, policyName, partitionKind, channel, fingerprint, TimeSpan.FromSeconds(60));
                else
                {
                    state = new PartitionWindowState();
                    states.Add(key, state);
                    lease = state.TryAcquire(policyName, partitionKind, channel, fingerprint, now, policy);
                }
            }
            else lease = state.TryAcquire(policyName, partitionKind, channel, fingerprint, now, policy);
        }

        var tags = new TagList
        {
            { "policy", policyName },
            { "partition_kind", partitionKind },
            { "channel", channel }
        };

        if (lease.IsAllowed)
        {
            AllowedCounter.Add(1, tags);
        }
        else
        {
            RejectedCounter.Add(1, tags);
            logger.LogWarning(
                "Connect ingress rate limit rejected policy {PolicyName} for {PartitionKind} on {Channel}. Fingerprint: {PartitionFingerprint}. Retry after {RetryAfterSeconds}s.",
                policyName,
                partitionKind,
                channel,
                fingerprint,
                Math.Max(1, (int)Math.Ceiling(lease.RetryAfter.TotalSeconds)));
        }

        return lease;
    }

    private static IReadOnlyDictionary<string, ConnectIngressRateLimitPolicy> BuildPolicies(IConfiguration configuration)
    {
        var merged = new Dictionary<string, ConnectIngressRateLimitPolicy>(DefaultPolicies, StringComparer.Ordinal);

        foreach (var policyName in DefaultPolicies.Keys)
        {
            var prefix = $"OpenParrot:Connect:IngressRateLimits:Policies:{policyName}";
            var burstLimit = ReadInt(configuration, $"{prefix}:BurstLimit", merged[policyName].BurstLimit);
            var burstWindowSeconds = ReadInt(configuration, $"{prefix}:BurstWindowSeconds", merged[policyName].BurstWindowSeconds);
            var sustainedLimit = ReadInt(configuration, $"{prefix}:SustainedLimit", merged[policyName].SustainedLimit);
            var sustainedWindowSeconds = ReadInt(configuration, $"{prefix}:SustainedWindowSeconds", merged[policyName].SustainedWindowSeconds);
            merged[policyName] = new ConnectIngressRateLimitPolicy(burstLimit, burstWindowSeconds, sustainedLimit, sustainedWindowSeconds);
        }

        return merged;
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
        => int.TryParse(configuration[key], out var value) ? value : fallback;

    private static string ComputeFingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private sealed class PartitionWindowState
    {
        public DateTimeOffset ExpiresAt { get; private set; }
        private readonly object gate = new();
        private DateTimeOffset burstWindowStartedAt = DateTimeOffset.MinValue;
        private int burstCount;
        private DateTimeOffset sustainedWindowStartedAt = DateTimeOffset.MinValue;
        private int sustainedCount;

        public ConnectIngressRateLimitLease TryAcquire(
            string policyName,
            string partitionKind,
            string channel,
            string fingerprint,
            DateTimeOffset now,
            ConnectIngressRateLimitPolicy policy)
        {
            lock (gate)
            {
                ExpiresAt = now.AddSeconds(Math.Max(policy.BurstWindowSeconds, policy.SustainedWindowSeconds));
                ResetWindowIfExpired(now, policy.BurstWindowSeconds, ref burstWindowStartedAt, ref burstCount);
                ResetWindowIfExpired(now, policy.SustainedWindowSeconds, ref sustainedWindowStartedAt, ref sustainedCount);

                var burstRetryAfter = burstCount >= policy.BurstLimit
                    ? burstWindowStartedAt.AddSeconds(policy.BurstWindowSeconds) - now
                    : TimeSpan.Zero;
                var sustainedRetryAfter = sustainedCount >= policy.SustainedLimit
                    ? sustainedWindowStartedAt.AddSeconds(policy.SustainedWindowSeconds) - now
                    : TimeSpan.Zero;

                if (burstRetryAfter > TimeSpan.Zero || sustainedRetryAfter > TimeSpan.Zero)
                {
                    return new ConnectIngressRateLimitLease(
                        false,
                        policyName,
                        partitionKind,
                        channel,
                        fingerprint,
                        burstRetryAfter > sustainedRetryAfter ? burstRetryAfter : sustainedRetryAfter);
                }

                burstCount++;
                sustainedCount++;
                return ConnectIngressRateLimitLease.Allowed(policyName, partitionKind, channel, fingerprint);
            }
        }

        private static void ResetWindowIfExpired(DateTimeOffset now, int windowSeconds, ref DateTimeOffset windowStartedAt, ref int count)
        {
            if (windowStartedAt == DateTimeOffset.MinValue || now >= windowStartedAt.AddSeconds(windowSeconds))
            {
                windowStartedAt = now;
                count = 0;
            }
        }
    }
}

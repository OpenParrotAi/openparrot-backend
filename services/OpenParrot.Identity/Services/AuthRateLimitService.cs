using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Identity.Services;

public static class AuthRateLimitPolicies
{
    public const string LoginSource = "LoginSource";
    public const string LoginSourceAccount = "LoginSourceAccount";
    public const string PasswordResetRequestSource = "PasswordResetRequestSource";
    public const string PasswordResetRequestAccount = "PasswordResetRequestAccount";
    public const string PasswordResetRedeemSource = "PasswordResetRedeemSource";
    public const string PasswordResetRedeemToken = "PasswordResetRedeemToken";
    public const string RefreshSource = "RefreshSource";
    public const string RefreshToken = "RefreshToken";
}

public sealed record AuthRateLimitPolicy(int BurstLimit, int BurstWindowSeconds, int SustainedLimit, int SustainedWindowSeconds);

public sealed class AuthRateLimitOptions
{
    private static readonly string[] PolicyNames =
    [
        AuthRateLimitPolicies.LoginSource,
        AuthRateLimitPolicies.LoginSourceAccount,
        AuthRateLimitPolicies.PasswordResetRequestSource,
        AuthRateLimitPolicies.PasswordResetRequestAccount,
        AuthRateLimitPolicies.PasswordResetRedeemSource,
        AuthRateLimitPolicies.PasswordResetRedeemToken,
        AuthRateLimitPolicies.RefreshSource,
        AuthRateLimitPolicies.RefreshToken
    ];

    private readonly IReadOnlyDictionary<string, AuthRateLimitPolicy> policies;

    private AuthRateLimitOptions(IReadOnlyDictionary<string, AuthRateLimitPolicy> policies)
    {
        this.policies = policies;
    }

    public static AuthRateLimitOptions Load(IConfiguration configuration)
    {
        var policies = new Dictionary<string, AuthRateLimitPolicy>(StringComparer.Ordinal);
        foreach (var name in PolicyNames)
        {
            var prefix = $"OpenParrot:Identity:AuthRateLimits:Policies:{name}";
            policies[name] = new AuthRateLimitPolicy(
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:BurstLimit", 1, 1_000_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:BurstWindowSeconds", 1, 86_400),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:SustainedLimit", 1, 10_000_000),
                OpenParrotPolicyConfiguration.RequiredInt32(configuration, $"{prefix}:SustainedWindowSeconds", 1, 604_800));
            if (policies[name].BurstWindowSeconds > policies[name].SustainedWindowSeconds
                || policies[name].BurstLimit > policies[name].SustainedLimit)
            {
                throw new InvalidOperationException($"{prefix} burst limits must not exceed sustained limits or windows.");
            }
        }

        return new AuthRateLimitOptions(policies);
    }

    public AuthRateLimitPolicy Get(string name) =>
        policies.TryGetValue(name, out var policy)
            ? policy
            : throw new InvalidOperationException($"Unknown auth rate-limit policy '{name}'.");
}

public enum AuthRateLimitDecision
{
    Allowed,
    Rejected,
    Unavailable
}

public sealed record AuthRateLimitLease(
    AuthRateLimitDecision Decision,
    string PolicyName,
    string PartitionFingerprint,
    TimeSpan RetryAfter);

public sealed class AuthRateLimitService(
    IdentityDbContext db,
    AuthRateLimitOptions options,
    TimeProvider timeProvider,
    ILogger<AuthRateLimitService> logger)
{
    private static readonly Meter Meter = new("OpenParrot.Identity.AuthRateLimits", "1.0.0");
    private static readonly Counter<long> AllowedCounter = Meter.CreateCounter<long>("openparrot.identity.auth_rate_limit.allowed");
    private static readonly Counter<long> RejectedCounter = Meter.CreateCounter<long>("openparrot.identity.auth_rate_limit.rejected");
    private static readonly Counter<long> UnavailableCounter = Meter.CreateCounter<long>("openparrot.identity.auth_rate_limit.unavailable");

    public async Task<AuthRateLimitLease> AcquireAsync(string policyName, string partitionKey, CancellationToken ct)
    {
        var policy = options.Get(policyName);
        var partitionHash = AuthRequestSecurity.HashPartition(partitionKey);
        var fingerprint = partitionHash[..12];
        var now = timeProvider.GetUtcNow();
        var connection = db.Database.GetDbConnection();
        var closeConnection = connection.State != ConnectionState.Open;

        try
        {
            if (closeConnection)
            {
                await connection.OpenAsync(ct);
            }

            await using var transaction = await connection.BeginTransactionAsync(ct);
            var burst = await IncrementWindowAsync(connection, transaction, policyName, partitionHash, "burst", now, policy.BurstWindowSeconds, policy.BurstLimit, ct);
            var sustained = await IncrementWindowAsync(connection, transaction, policyName, partitionHash, "sustained", now, policy.SustainedWindowSeconds, policy.SustainedLimit, ct);
            await transaction.CommitAsync(ct);

            var retryAfter = MaxRetryAfter(now, burst, sustained);
            var rejected = burst.Count > policy.BurstLimit || sustained.Count > policy.SustainedLimit;
            var tags = new TagList { { "policy", policyName } };
            if (!rejected)
            {
                AllowedCounter.Add(1, tags);
                logger.LogDebug(
                    "Auth rate limit allowed policy {PolicyName}. Partition fingerprint: {PartitionFingerprint}.",
                    policyName,
                    fingerprint);
                return new AuthRateLimitLease(AuthRateLimitDecision.Allowed, policyName, fingerprint, TimeSpan.Zero);
            }

            RejectedCounter.Add(1, tags);
            logger.LogWarning(
                "Auth rate limit rejected policy {PolicyName}. Partition fingerprint: {PartitionFingerprint}. Retry after {RetryAfterSeconds}s.",
                policyName,
                fingerprint,
                Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)));
            return new AuthRateLimitLease(AuthRateLimitDecision.Rejected, policyName, fingerprint, retryAfter);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            UnavailableCounter.Add(1, new TagList { { "policy", policyName } });
            logger.LogError(
                ex,
                "Auth rate-limit store is unavailable for policy {PolicyName}. Partition fingerprint: {PartitionFingerprint}.",
                policyName,
                fingerprint);
            return new AuthRateLimitLease(AuthRateLimitDecision.Unavailable, policyName, fingerprint, TimeSpan.Zero);
        }
        finally
        {
            if (closeConnection && connection.State == ConnectionState.Open)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<WindowResult> IncrementWindowAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction,
        string policyName,
        string partitionHash,
        string windowKind,
        DateTimeOffset now,
        int windowSeconds,
        int limit,
        CancellationToken ct)
    {
        var unixSeconds = now.ToUnixTimeSeconds();
        var windowStartedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds - (unixSeconds % windowSeconds));
        var windowEndsAt = windowStartedAt.AddSeconds(windowSeconds);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO "AuthRateLimitBuckets"
                ("PolicyName", "PartitionHash", "WindowKind", "WindowStartedAt", "WindowEndsAt", "AttemptCount")
            VALUES (@policy, @partition, @kind, @started, @ends, 1)
            ON CONFLICT ("PolicyName", "PartitionHash", "WindowKind", "WindowStartedAt")
            DO UPDATE SET "AttemptCount" = LEAST("AuthRateLimitBuckets"."AttemptCount" + 1, @cap)
            RETURNING "AttemptCount";
            """;
        AddParameter(command, "policy", policyName);
        AddParameter(command, "partition", partitionHash);
        AddParameter(command, "kind", windowKind);
        AddParameter(command, "started", windowStartedAt);
        AddParameter(command, "ends", windowEndsAt);
        AddParameter(command, "cap", (long)limit + 1);
        var result = await command.ExecuteScalarAsync(ct);
        return new WindowResult(Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture), windowEndsAt, limit);
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static TimeSpan MaxRetryAfter(DateTimeOffset now, params WindowResult[] windows) =>
        windows
            .Where(window => window.Count > window.Limit)
            .Select(window => window.EndsAt - now)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();

    private sealed record WindowResult(long Count, DateTimeOffset EndsAt, int Limit);
}

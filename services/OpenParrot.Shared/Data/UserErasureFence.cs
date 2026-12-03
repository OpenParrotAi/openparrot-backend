using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Linq.Expressions;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Data;

public sealed class UserErasureTombstone
{
    [Key, MaxLength(64)]
    public string UserIdHash { get; set; } = "";
    public DateTimeOffset ErasedAt { get; set; }
}

/// <summary>Serializes user writes and permanent erasure without retaining the original identity.</summary>
public static class UserErasureFence
{
    public const string Anonymous = "erased";
    public const string RedactedDetails = "Personal account data erased.";

    public static string? ResourceKey(string property, string value, string? agentId = null) => property switch
    {
        "UserId" or "OwnerUserId" or "CreatorUserId" or "GranteeUserId" => value,
        "RunId" or "AgentId" or "PlanId" or "TemplateId" or "ChatSessionId" or "ProjectId" => $"{property}:{value}",
        "JobId" when agentId is not null => JobKey(agentId, value),
        "OwnerAgentId" or "TargetAgentId" or "SourceAgentId" => $"AgentId:{value}",
        "WorkflowPlanId" or "WorkflowArtifactPlanId" => $"PlanId:{value}",
        _ => null
    };

    public static string JobKey(string agentId, string jobId)
        => $"JobId:{JsonSerializer.Serialize(new[] { agentId, jobId })}";

    // Jobs are unique within an agent, not globally. Keep that boundary in
    // both durable fences and the SQL predicate used for scheduler cleanup.
    public static Expression<Func<T, bool>> MatchesOwnedJobs<T>(IReadOnlyList<UserErasureOwnedJob> jobs)
    {
        var row = Expression.Parameter(typeof(T), "row");
        Expression predicate = Expression.Constant(false);
        foreach (var group in jobs.GroupBy(x => x.AgentId, StringComparer.Ordinal))
        {
            var sameAgent = Expression.Equal(Expression.Property(row, "AgentId"), Expression.Constant(group.Key));
            var containsJob = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(string)],
                Expression.Constant(group.Select(x => x.JobId).Distinct().ToArray()), Expression.Property(row, "JobId"));
            predicate = Expression.OrElse(predicate, Expression.AndAlso(sameAgent, containsJob));
        }
        return Expression.Lambda<Func<T, bool>>(predicate, row);
    }

    public static string Hash(string key)
    {
        var normalized = key.Trim().Normalize();
        // Account identifiers use the established lifecycle normalization.
        // Resource identifiers retain case, matching their database keys.
        if (!new[] { "RunId:", "AgentId:", "PlanId:", "TemplateId:", "ChatSessionId:", "ProjectId:", "JobId:" }
            .Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal)))
            normalized = normalized.ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public static async Task<bool> LockAndCheckAsync(DbConnection connection, DbTransaction transaction,
        string userId, CancellationToken ct)
    {
        var hash = Hash(userId);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@hash, 0));";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "hash";
        parameter.Value = hash;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM \"UserErasureTombstones\" WHERE \"UserIdHash\" = @hash);";
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public static async Task MarkAsync(DbConnection connection, DbTransaction transaction, string userId, CancellationToken ct)
    {
        await LockAndCheckAsync(connection, transaction, userId, ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO \"UserErasureTombstones\" (\"UserIdHash\", \"ErasedAt\") VALUES (@hash, CURRENT_TIMESTAMP) ON CONFLICT DO NOTHING;";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "hash";
        parameter.Value = Hash(userId);
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(ct);
    }
}

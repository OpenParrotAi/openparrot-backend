using System.Collections.Concurrent;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

/// <summary>
/// Channel-agnostic mirror of a pending <c>user_question</c>. Populated by the
/// delivery endpoint (or the SSE bridge) when a question is published, and
/// consulted by the client-facing answer endpoint to validate the
/// <c>runId</c>/<c>channelKind</c> pair before forwarding to Route.
/// </summary>
public sealed record PendingChannelQuestion(
    string QuestionId,
    string RunId,
    string AgentId,
    string UserId,
    ChannelKind Channel,
    IReadOnlyList<string> Headers,
    DateTimeOffset ExpiresAt);

public interface IConnectQuestionContextCache
{
    void Put(PendingChannelQuestion question);
    PendingChannelQuestion? Get(string questionId);
    void Remove(string questionId);
}

public sealed class ConnectQuestionContextCache : IConnectQuestionContextCache
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, PendingChannelQuestion> _byQuestionId = new(StringComparer.Ordinal);
    private readonly ILogger<ConnectQuestionContextCache> _logger;

    public ConnectQuestionContextCache(ILogger<ConnectQuestionContextCache> logger)
    {
        _logger = logger;
    }

    public void Put(PendingChannelQuestion question)
    {
        _byQuestionId[question.QuestionId] = question;
        Sweep();
    }

    public PendingChannelQuestion? Get(string questionId)
    {
        Sweep();
        return _byQuestionId.TryGetValue(questionId, out var found) ? found : null;
    }

    public void Remove(string questionId)
    {
        _byQuestionId.TryRemove(questionId, out _);
    }

    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _byQuestionId)
        {
            if (pair.Value.ExpiresAt < now)
            {
                if (_byQuestionId.TryRemove(pair.Key, out var removed))
                {
                    _logger.LogDebug(
                        "ConnectQuestionContextCache swept expired question {QuestionId} for agent {AgentId} channel {Channel}.",
                        removed.QuestionId, removed.AgentId, removed.Channel);
                }
            }
        }
    }

    /// <summary>
    /// The cache is a pure optimization now: questions are durable in Session and
    /// the answer endpoint falls through to a Route lookup on cache miss, so the
    /// TTL no longer needs to track any question timeout (questions do not expire).
    /// </summary>
    public static TimeSpan ResolveTtl(IConfiguration? config = null)
    {
        if (config is not null
            && int.TryParse(config["OpenParrot:UserQuestion:ContextCacheTtlSeconds"], out var configured)
            && configured > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(configured, 24 * 60 * 60));
        }
        return DefaultTtl;
    }
}

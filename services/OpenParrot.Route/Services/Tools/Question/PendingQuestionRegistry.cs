using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Result of a resolved user_question, delivered to the model when the
/// <see cref="UserQuestionTool"/> unblocks. Exactly one of the three
/// status values is set on a returned instance.
/// </summary>
public enum UserQuestionStatus
{
    Answered,
    Timeout,
    Dismissed,
    UnsupportedChannel,
    Cancelled
}

public sealed record UserQuestionResolution(
    UserQuestionStatus Status,
    IReadOnlyList<UserQuestionAnswer> Answers);

/// <summary>
/// Per-run entry tracked while a <c>user_question</c> tool call is waiting
/// in-process during the interactive window. Holds the
/// <see cref="TaskCompletionSource{TResult}"/> the tool awaits. Durability
/// lives in Session's PendingQuestions store, not here: entries have no
/// deadline, and a question that outlives the window suspends the run
/// instead of expiring.
/// </summary>
public sealed class PendingQuestionEntry
{
    public required string QuestionId { get; init; }
    public required string RunId { get; init; }
    public required string ToolCallId { get; init; }
    public required string AgentId { get; init; }
    public string? OwnerAgentId { get; init; }
    public string? AskingAgentDisplayName { get; init; }
    public required string UserId { get; init; }
    public required ChannelKind Channel { get; init; }
    public required IReadOnlyList<QuestionDescriptor> Questions { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public TaskCompletionSource<UserQuestionResolution> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// In-process map of pending user_question entries. Route-owned; Connect posts
/// answers back to the <c>/api/route/runs/{runId}/questions/{questionId}/answer</c>
/// endpoint which calls <see cref="ResolveAsync"/>.
/// </summary>
public interface IPendingQuestionRegistry
{
    PendingQuestionEntry Register(PendingQuestionEntry entry);

    bool TryGet(string questionId, out PendingQuestionEntry? entry);

    bool Resolve(string questionId, UserQuestionResolution resolution);

    /// <summary>Removes the entry without resolving. Returns true if the entry was found.</summary>
    bool Discard(string questionId);

    /// <summary>
    /// Returns a snapshot of all currently-pending entries for read-only inspection
    /// (e.g. counting per-run pending questions without modifying the registry).
    /// </summary>
    IReadOnlyCollection<PendingQuestionEntry> SnapshotForCounting();
}

public sealed class PendingQuestionRegistry : IPendingQuestionRegistry
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingQuestionEntry> _entries = new(StringComparer.Ordinal);
    private readonly ILogger<PendingQuestionRegistry> _logger;

    public PendingQuestionRegistry(ILogger<PendingQuestionRegistry> logger)
    {
        _logger = logger;
    }

    public PendingQuestionEntry Register(PendingQuestionEntry entry)
    {
        if (!_entries.TryAdd(entry.QuestionId, entry))
        {
            throw new InvalidOperationException($"Question '{entry.QuestionId}' is already pending.");
        }
        return entry;
    }

    public bool TryGet(string questionId, out PendingQuestionEntry? entry)
    {
        var success = _entries.TryGetValue(questionId, out var found);
        entry = found;
        return success;
    }

    public bool Resolve(string questionId, UserQuestionResolution resolution)
    {
        if (!_entries.TryRemove(questionId, out var entry))
        {
            return false;
        }
        entry.Completion.TrySetResult(resolution);
        _logger.LogDebug(
            "user_question {QuestionId} for run {RunId} resolved in-process as {Status}.",
            entry.QuestionId, entry.RunId, resolution.Status);
        return true;
    }

    public bool Discard(string questionId)
    {
        return _entries.TryRemove(questionId, out _);
    }

    public IReadOnlyCollection<PendingQuestionEntry> SnapshotForCounting() => _entries.Values.ToArray();
}

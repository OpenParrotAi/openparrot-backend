using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

/// <summary>
/// Signals that one Route worker attempt failed after its run was persisted. The worker may retry
/// the queue item, so subscribers must not treat this exception as a terminal delegation result.
/// </summary>
public sealed class AgentRunAttemptFailedException(
    string runId,
    string failureReason,
    Exception innerException,
    bool requestMessagePersisted = false, bool mayHaveSideEffects = false)
    : Exception(failureReason, innerException)
{
    public const string PersistedFailurePrefix = "route_attempt_failed_retryable: ";

    public string RunId { get; } = runId;
    public string FailureReason { get; } = failureReason;
    public bool RequestMessagePersisted { get; } = requestMessagePersisted;

    public bool CanRetry => !mayHaveSideEffects && InnerException is not LlmProviderCallException
    {
        FailureKind: LlmProviderFailureKind.Request or LlmProviderFailureKind.Configuration
    };

    public string PersistedFailureReason => CanRetry ? PersistedFailurePrefix + FailureReason : FailureReason;

    public static bool IsRetryablePersistedFailure(string? failureReason)
        => failureReason?.StartsWith(PersistedFailurePrefix, StringComparison.Ordinal) == true;
}

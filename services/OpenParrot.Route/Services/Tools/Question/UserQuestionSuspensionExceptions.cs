namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Thrown by <see cref="UserQuestionTool"/> when the interactive wait window
/// elapses (or the worker shuts down) while the question is durably persisted.
/// The orchestrator translates this into a <c>WaitingForInput</c> run: the
/// question stays pending with no deadline and the worker is freed; the answer
/// later resumes work through a continuation run.
/// </summary>
public sealed class RunSuspendedForUserInputException(string questionId, string toolCallId, string toolName)
    : Exception($"Run suspended waiting for user input on question '{questionId}'.")
{
    public string QuestionId { get; } = questionId;
    public string ToolCallId { get; } = toolCallId;
    public string ToolName { get; } = toolName;
}

/// <summary>
/// Thrown by <see cref="UserQuestionTool"/> when the user explicitly stops the
/// waiting run instead of answering. The orchestrator terminates the run as
/// <c>Failed</c> with reason <c>cancelled_by_user</c>.
/// </summary>
public sealed class RunCancelledByUserException(string questionId)
    : Exception($"Run cancelled by the user while question '{questionId}' was pending.")
{
    public string QuestionId { get; } = questionId;
}

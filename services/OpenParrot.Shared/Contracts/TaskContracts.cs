namespace OpenParrot.Shared.Contracts;

public static class AgentTaskPrompt
{
    private const string RequirementsMarker = "<<OPENPARROT_TASK_EXECUTION_REQUIREMENTS>>";
    private const string RequirementsEndMarker = "<<END_OPENPARROT_TASK_EXECUTION_REQUIREMENTS>>";
    private const string ExecutionRequirements = """
Task completion requirements:
- Respond in the language of the original request unless it explicitly asks for another language.
- For conversational or informational requests, answer normally; do not invent a change that the user did not request.
- When the task requests changes, apply them instead of only describing them.
- For scheduled-job work, make the job message an unambiguous end-user request that will execute the intended work without a follow-up question.
- When a job should run a skill, explicitly instruct the future run to use that skill and do the requested work; avoid bare skill identifiers or administrative wording in the job message.
- When the request implies a local schedule, use an explicit time zone when one can be determined; otherwise state the assumption clearly in the final response.
""";

    public static string Build(string description) =>
        $"{description}\n\n{RequirementsMarker}\n{ExecutionRequirements}\n{RequirementsEndMarker}";

    public static string ExtractUserRequest(string message)
    {
        var suffix = $"\n\n{RequirementsMarker}\n{ExecutionRequirements}\n{RequirementsEndMarker}";
        return message.EndsWith(suffix, StringComparison.Ordinal)
            ? message[..^suffix.Length]
            : message;
    }
}

public enum AgentTaskStatus
{
    Backlog = 0,
    Todos = 1,
    InProgress = 2,
    Done = 3,
    Failed = 4,
    Configured = 5,
    WaitingForInput = 6
}

public sealed record ConfiguredTaskSkillArtifact(
    string AgentId,
    string Name,
    string? ShortName = null
);

public sealed record ConfiguredTaskJobArtifact(
    string AgentId,
    string JobId,
    string Name
);

public sealed record ConfiguredTaskArtifacts(
    IReadOnlyList<ConfiguredTaskSkillArtifact> Skills,
    IReadOnlyList<ConfiguredTaskJobArtifact> Jobs
);

public sealed record AgentTask(
    string TaskId,
    string AgentId,
    string UserId,
    string Title,
    string Description,
    AgentTaskStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null,
    string? RunId = null,
    string? ResultSummary = null,
    string? FailureReason = null,
    ConfiguredTaskArtifacts? ConfiguredArtifacts = null
);

public sealed record AgentTaskCreate(
    string UserId,
    string AgentId,
    string Title,
    string Description
);

public sealed record AgentTaskBacklogUpdate(
    string UserId,
    string AgentId,
    string Title,
    string Description
);

public sealed record AgentTaskDispatchRequest(string UserId);

public sealed record AgentTaskFailureRequest(string FailureReason);

public static class AgentTaskCorrelation
{
    private const string Prefix = "task:";

    public static string Build(string taskId) => $"{Prefix}{taskId}";

    public static bool TryParse(string? correlationId, out string taskId)
    {
        taskId = string.Empty;
        if (string.IsNullOrWhiteSpace(correlationId) || !correlationId.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        taskId = correlationId[Prefix.Length..];
        return !string.IsNullOrWhiteSpace(taskId);
    }
}

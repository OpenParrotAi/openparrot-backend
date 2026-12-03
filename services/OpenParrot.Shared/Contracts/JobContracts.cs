namespace OpenParrot.Shared.Contracts;

public sealed record AgentJobDefinition(
    string AgentId,
    string JobId,
    string Name,
    string Description,
    string Schedule,
    string Message,
    bool Enabled,
    string? TimeZone = null,
    string? CreatorUserId = null,
    JobExecutionMode ExecutionMode = JobExecutionMode.Message,
    string? DelegationTemplateId = null
);

public sealed record AgentJobRegistryIssue(
    string Message,
    string AgentId,
    string? JobId = null
);

public sealed record AgentJobRegistrySnapshot(
    IReadOnlyDictionary<string, IReadOnlyList<AgentJobDefinition>> JobsByAgent,
    IReadOnlyList<AgentJobRegistryIssue> Issues
);
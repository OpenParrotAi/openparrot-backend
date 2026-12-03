namespace OpenParrot.Shared.Contracts;

public static class DeletionResourceTypes
{
    public const string Skill = "skill";
    public const string Job = "job";
    public const string Workflow = "workflow";
}

public static class DeletionReferenceKinds
{
    public const string AgentSkillApproval = "agentSkillApproval";
    public const string ScheduledJobWorkflow = "scheduledJobWorkflow";
    public const string WorkflowShare = "workflowShare";
}

public sealed record DeletionReference(
    string Kind,
    string ResourceId,
    string DisplayName,
    string? ParentId = null,
    string? ParentDisplayName = null,
    string? Detail = null
);

public sealed record DeletionImpact(
    string ResourceType,
    string ResourceId,
    IReadOnlyList<DeletionReference> References,
    int HiddenReferenceCount = 0
)
{
    public int TotalReferenceCount => References.Count + HiddenReferenceCount;
}

namespace OpenParrot.Route.Data;

/// <summary>
/// Persisted plan record for multi-agent delegation. Plan rows live in the Route database
/// because the plan represents routing/scheduling state — not conversation state.
/// </summary>
public sealed class DelegationPlanEntity
{
    public long Id { get; set; }
    public string? ChatSessionId { get; set; }
    public required string PlanId { get; set; }
    public required string OwnerAgentId { get; set; }
    /// <summary>Root user-facing agent for questions and notifications; independent of the plan controller.</summary>
    public string? DelegationOwnerAgentId { get; set; }
    public required string OwnerUserId { get; set; }
    public string? OwnerRunId { get; set; }
    public string? OwnerToolCallId { get; set; }
    public int Channel { get; set; }
    public required string Status { get; set; }
    /// <summary>Deprecated singleton mirror retained for older API clients.</summary>
    public string? FinalNodeId { get; set; }
    /// <summary>Canonical JSON array of workflow output node ids; null on legacy rows.</summary>
    public string? OutputNodeIdsJson { get; set; }
    public required string UserPromptSnapshot { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? FailureReason { get; set; }
    /// <summary>Once-write idempotency sentinel for the resume-run enqueue.</summary>
    public string? ResumeRunId { get; set; }
    public DateTimeOffset? ResumeEnqueuedAt { get; set; }
    /// <summary>Optional immutable input supplied when a reusable template is started.</summary>
    public string? Input { get; set; }
    /// <summary>Agent that receives the terminal resume; defaults to OwnerAgentId for legacy plans.</summary>
    public string? ResumeAgentId { get; set; }
    /// <summary>Preserves the initiating request correlation across workflow completion.</summary>
    public string? ResumeCorrelationId { get; set; }
    public string? ResumeJobId { get; set; }
    /// <summary>Optional reference to the <see cref="DelegationPlanTemplateEntity"/> this plan was instantiated from.</summary>
    public string? TemplateId { get; set; }
}

/// <summary>
/// Persisted node record for a delegation plan. <see cref="DependsOnJson"/> stores a JSON array of
/// <c>nodeId</c> strings (referencing other nodes in the same plan).
/// </summary>
public sealed class DelegationNodeEntity
{
    public long Id { get; set; }
    public required string PlanId { get; set; }
    public required string NodeId { get; set; }
    public required string TargetAgentId { get; set; }
    public required string Task { get; set; }
    public required string DependsOnJson { get; set; }
    public bool ContinueOnFailure { get; set; }
    public bool IncludeConversationHistory { get; set; }
    public required string Status { get; set; }
    /// <summary>Correlation id assigned to the child <see cref="OpenParrot.Shared.Contracts.AgentRequest"/>.</summary>
    public string? DelegationId { get; set; }
    public string? ChildRunId { get; set; }
    public string? MessageRecoverySourceRunId { get; set; }
    public int MessageRecoveryAttemptCount { get; set; }
    public DateTimeOffset? MessageRecoveryEnqueuedAt { get; set; }
    public string? FinalText { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>
/// Persistent, reusable plan template authored visually in the Tauri app. Running a template
/// instantiates a regular <see cref="DelegationPlanEntity"/> via the route queue.
/// </summary>
public sealed class DelegationPlanTemplateEntity
{
    public long Id { get; set; }
    public required string TemplateId { get; set; }
    public required string OwnerUserId { get; set; }
    public required string OwnerAgentId { get; set; }
    public required string Name { get; set; }
    public string? ShortName { get; set; }
    public string Availability { get; set; } = "User";
    public string Editability { get; set; } = "User";
    public required string Description { get; set; }
    /// <summary>Deprecated singleton mirror retained for older API clients.</summary>
    public string? FinalNodeId { get; set; }
    /// <summary>Canonical JSON array of workflow output node ids; null on legacy rows.</summary>
    public string? OutputNodeIdsJson { get; set; }
    /// <summary>JSON serialised <see cref="OpenParrot.Shared.Contracts.DelegationPlanNodeSubmission"/> array.</summary>
    public required string NodesJson { get; set; }
    /// <summary>JSON serialised <see cref="OpenParrot.Shared.Contracts.DelegationPlanTemplateNodeLayout"/> array.</summary>
    public required string LayoutJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Durable, user-facing publication state for a terminal workflow plan.</summary>
public sealed class WorkflowResultPublicationEntity
{
    public long Id { get; set; }
    public required string PlanId { get; set; }
    public required string OwnerUserId { get; set; }
    public string? TemplateId { get; set; }
    public required string WorkflowName { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class WorkflowResultShareEntity
{
    public long Id { get; set; }
    public required string PlanId { get; set; }
    public required string GranteeUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DelegationPlanTemplateShareEntity
{
    public long Id { get; set; }
    public required string TemplateId { get; set; }
    public required string GranteeUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

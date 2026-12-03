namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Status values used for delegation plans. Mirrors run-style lifecycle.
/// </summary>
public enum DelegationPlanStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// Status values used for individual delegation plan nodes.
/// </summary>
public enum DelegationNodeStatus
{
    /// <summary>Node has unmet dependencies and is waiting.</summary>
    Blocked,
    /// <summary>Node has been enqueued to the Route queue but not yet picked up.</summary>
    Queued,
    /// <summary>Child run has started executing.</summary>
    Running,
    /// <summary>Child run is suspended on a durable user question.</summary>
    WaitingForInput,
    /// <summary>Child run finished successfully.</summary>
    Completed,
    /// <summary>Child run finished with a failure.</summary>
    Failed,
    /// <summary>Node was skipped because an upstream node failed and continueOnFailure was false.</summary>
    Skipped
}

/// <summary>Controls whether a workflow is visible only to its owner or to all users.</summary>
public enum WorkflowAvailability
{
    User,
    Global
}

/// <summary>Controls whether a globally visible workflow may be changed by non-owners.</summary>
public enum WorkflowEditability
{
    User,
    Global
}

/// <summary>
/// Author-facing description of a single node when submitting a plan. <paramref name="NodeId"/>
/// is the canonical node name and literal workflow result-folder segment; it must be a unique
/// 1-64 character lowercase slug.
/// </summary>
public sealed record DelegationPlanNodeSubmission(
    string NodeId,
    string TargetAgentId,
    string Task,
    IReadOnlyList<string>? DependsOn = null,
    bool ContinueOnFailure = false,
    bool IncludeConversationHistory = false
);

/// <summary>
/// Full plan submission payload accepted by the agent_delegation_plan built-in tool.
/// </summary>
public sealed record DelegationPlanSubmission(
    IReadOnlyList<DelegationPlanNodeSubmission> Nodes,
    string? FinalNodeId = null,
    IReadOnlyList<string>? OutputNodeIds = null
);

/// <summary>
/// Response document returned by the agent_delegation_plan and agent_delegation_plan_status tools
/// and by the GET /api/route/plans/{planId} endpoint.
/// </summary>
public sealed record DelegationPlanDocument(
    string PlanId,
    string OwnerAgentId,
    string OwnerUserId,
    ChannelKind Channel,
    string Status,
    string? FinalNodeId,
    string? FinalText,
    string? FailureReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    string? ResumeRunId,
    IReadOnlyList<DelegationPlanNodeDocument> Nodes,
    string? ArtifactManifestRef = null,
    string? ArtifactManifestWorkspacePath = null,
    IReadOnlyList<WorkflowArtifactDocument>? Artifacts = null,
    string? Input = null,
    string? TemplateId = null,
    string? ResultRef = null,
    IReadOnlyList<string>? OutputNodeIds = null
);

/// <summary>Named-user access to a reusable workflow or one shared, curated workflow result.</summary>
public sealed record WorkflowShareGrant(
    string GranteeUserId,
    DateTimeOffset CreatedAt,
    string? Email = null,
    string? DisplayName = null
);

public sealed record WorkflowShareCreateRequest(string RecipientEmail);
public sealed record WorkflowResultGrantRequest(string OwnerUserId, string GranteeUserId);
public sealed record WorkflowTemplateGrantRequest(string OwnerUserId, string GranteeUserId);

/// <summary>A user-facing, durable snapshot of one terminal workflow plan.</summary>
public sealed record WorkflowResultDocument(
    string PlanId,
    string OwnerUserId,
    string? TemplateId,
    string WorkflowName,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset PublishedAt,
    string ResultRef,
    bool IsSharedWithCurrentUser = false
);

/// <summary>
/// Node-level status entry inside a plan document.
/// </summary>
public sealed record DelegationPlanNodeDocument(
    string NodeId,
    string TargetAgentId,
    string Status,
    IReadOnlyList<string> DependsOn,
    bool ContinueOnFailure,
    bool IncludeConversationHistory,
    string? DelegationId,
    string? ChildRunId,
    string? FinalText,
    string? FailureReason,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? InputManifestRef = null,
    string? InputManifestWorkspacePath = null,
    string? ResultRef = null,
    string? ResultWorkspacePath = null,
    string? OutputDirectoryRef = null,
    string? OutputDirectoryWorkspacePath = null,
    IReadOnlyList<WorkflowArtifactDocument>? Artifacts = null
);

/// <summary>
/// Durable file output produced by a workflow node and indexed under the workflow-run artifact
/// root. <see cref="Ref"/> is the logical workflow URI; <see cref="WorkspacePath"/> is the
/// workspace-relative path that built-in file tools can read.
/// </summary>
public sealed record WorkflowArtifactDocument(
    string ArtifactId,
    string NodeId,
    string Name,
    string RelativePath,
    string Ref,
    string WorkspacePath,
    string MediaType,
    long SizeBytes,
    string Sha256,
    DateTimeOffset UpdatedAt
);

/// <summary>
/// 2D layout for a single node in the visual editor. Persisted alongside the template so
/// reopening it recreates the canvas exactly as the author left it.
/// </summary>
public sealed record DelegationPlanTemplateNodeLayout(
    string NodeId,
    double X,
    double Y
);

/// <summary>
/// Persistent, reusable description of a delegation plan that the user authored visually.
/// Running a template instantiates a normal <see cref="DelegationPlanDocument"/>.
/// </summary>
public sealed record DelegationPlanTemplateDocument(
    string TemplateId,
    string OwnerUserId,
    string OwnerAgentId,
    string Name,
    string Description,
    string? FinalNodeId,
    IReadOnlyList<DelegationPlanNodeSubmission> Nodes,
    IReadOnlyList<DelegationPlanTemplateNodeLayout> Layout,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ShortName = null,
    WorkflowAvailability Availability = WorkflowAvailability.User,
    WorkflowEditability Editability = WorkflowEditability.User,
    bool IsSharedWithCurrentUser = false,
    IReadOnlyList<string>? OutputNodeIds = null
);

/// <summary>
/// Upsert payload for plan templates. Every nodeId is its user-visible canonical name and
/// literal result-folder segment.
/// </summary>
public sealed record DelegationPlanTemplateUpsertRequest(
    string OwnerUserId,
    string OwnerAgentId,
    string Name,
    string Description,
    string? FinalNodeId,
    IReadOnlyList<DelegationPlanNodeSubmission> Nodes,
    IReadOnlyList<DelegationPlanTemplateNodeLayout>? Layout = null,
    string? ShortName = null,
    WorkflowAvailability Availability = WorkflowAvailability.User,
    WorkflowEditability Editability = WorkflowEditability.User,
    IReadOnlyList<string>? OutputNodeIds = null
);

/// <summary>
/// Run-handle returned when the user triggers <c>POST /api/route/plan-templates/{id}/run</c>.
/// </summary>
public sealed record DelegationPlanTemplateRunRequest(
    string UserId,
    ChannelKind Channel = ChannelKind.App,
    string? Input = null,
    string? ExecutionAgentId = null,
    string? CorrelationId = null,
    string? JobId = null,
    string? WorkflowResultPlanId = null
);

/// <summary>Artifacts that can be explicitly invoked by a user through an agent.</summary>
public sealed record InvocationCatalog(
    IReadOnlyList<SkillRecord> Skills,
    IReadOnlyList<DelegationPlanTemplateDocument> Workflows
);

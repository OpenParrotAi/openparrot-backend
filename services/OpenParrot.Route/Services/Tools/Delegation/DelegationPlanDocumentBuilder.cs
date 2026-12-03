using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Delegation;

public interface IDelegationPlanDocumentBuilder
{
    Task<DelegationPlanDocument?> BuildAsync(string planId, CancellationToken cancellationToken);
}

public sealed class DelegationPlanDocumentBuilder : IDelegationPlanDocumentBuilder
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWorkflowArtifactStore _artifactStore;
    private readonly ILogger<DelegationPlanDocumentBuilder> _logger;

    public DelegationPlanDocumentBuilder(
        IServiceScopeFactory scopeFactory,
        IWorkflowArtifactStore artifactStore,
        ILogger<DelegationPlanDocumentBuilder>? logger = null)
    {
        _scopeFactory = scopeFactory;
        _artifactStore = artifactStore;
        _logger = logger ?? NullLogger<DelegationPlanDocumentBuilder>.Instance;
    }

    public async Task<DelegationPlanDocument?> BuildAsync(string planId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
        var plan = await store.GetPlanAsync(planId, cancellationToken);
        if (plan is null)
        {
            return null;
        }
        var nodes = await store.GetNodesAsync(planId, cancellationToken);

        WorkflowPlanArtifactSnapshot? artifactSnapshot = null;
        try
        {
            artifactSnapshot = _artifactStore.GetPlanSnapshot(planId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Workflow artifact snapshot for plan {PlanId} is unavailable; returning database-backed run status.",
                planId);
        }

        var nodeDocs = nodes.Select(n =>
        {
            WorkflowNodeArtifactSnapshot? nodeArtifacts = null;
            artifactSnapshot?.Nodes.TryGetValue(n.NodeId, out nodeArtifacts);
            WorkflowNodeArtifactPaths? paths = null;
            try
            {
                paths = _artifactStore.GetNodePaths(planId, n.NodeId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Workflow artifact paths for plan {PlanId} node {NodeId} are unavailable; returning database-backed node status.",
                    planId,
                    n.NodeId);
            }
            return new DelegationPlanNodeDocument(
            NodeId: n.NodeId,
            TargetAgentId: n.TargetAgentId,
            Status: n.Status,
            DependsOn: DelegationPlanStore.DeserializeDependencies(n.DependsOnJson),
            ContinueOnFailure: n.ContinueOnFailure,
            IncludeConversationHistory: n.IncludeConversationHistory,
            DelegationId: n.DelegationId,
            ChildRunId: n.ChildRunId,
            FinalText: n.FinalText,
            FailureReason: n.FailureReason,
            StartedAt: n.StartedAt,
            CompletedAt: n.CompletedAt,
            InputManifestRef: nodeArtifacts?.InputManifestRef ?? paths?.InputManifestRef,
            InputManifestWorkspacePath: nodeArtifacts?.InputManifestWorkspacePath ?? paths?.InputManifestWorkspacePath,
            ResultRef: nodeArtifacts?.ResultRef ?? paths?.ResultRef,
            ResultWorkspacePath: nodeArtifacts?.ResultWorkspacePath ?? paths?.ResultWorkspacePath,
            OutputDirectoryRef: nodeArtifacts?.OutputDirectoryRef ?? paths?.OutputDirectoryRef,
            OutputDirectoryWorkspacePath: nodeArtifacts?.OutputDirectoryWorkspacePath ?? paths?.OutputDirectoryWorkspacePath,
            Artifacts: nodeArtifacts?.Artifacts);
        }).ToList();

        var outputNodeIds = DelegationPlanStore.ResolveOutputNodeIds(plan, nodes);
        var finalNode = outputNodeIds.Count == 1
            ? nodeDocs.FirstOrDefault(n => n.NodeId == outputNodeIds[0])
            : null;

        return new DelegationPlanDocument(
            PlanId: plan.PlanId,
            OwnerAgentId: plan.OwnerAgentId,
            OwnerUserId: plan.OwnerUserId,
            Channel: (ChannelKind)plan.Channel,
            Status: plan.Status,
            FinalNodeId: outputNodeIds.Count == 1 ? outputNodeIds[0] : null,
            FinalText: finalNode?.FinalText,
            FailureReason: plan.FailureReason,
            CreatedAt: plan.CreatedAt,
            CompletedAt: plan.CompletedAt,
            ResumeRunId: plan.ResumeRunId,
            Nodes: nodeDocs,
            ArtifactManifestRef: artifactSnapshot?.ManifestRef,
            ArtifactManifestWorkspacePath: artifactSnapshot?.ManifestWorkspacePath,
            Artifacts: artifactSnapshot?.Artifacts,
            Input: plan.Input,
            TemplateId: plan.TemplateId,
            ResultRef: $"workflow://{Uri.EscapeDataString(plan.PlanId)}/summary.md",
            OutputNodeIds: outputNodeIds);
    }
}

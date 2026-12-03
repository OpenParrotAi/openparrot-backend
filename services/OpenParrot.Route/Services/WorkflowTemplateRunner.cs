using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Delegation;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

/// <summary>Creates a plan from a reusable template using the invoking agent's current permissions.</summary>
public sealed class WorkflowTemplateRunner(
    IServiceScopeFactory scopeFactory,
    PlanScheduler planScheduler,
    IDelegationPlanDocumentBuilder planBuilder,
    AgentRuntimeConfigResolver agentConfigResolver,
    RouteUsageLimitGuard usageLimitGuard,
    IWorkflowResultStore workflowResults)
{
    public async Task<DelegationPlanDocument> RunAsync(
        DelegationPlanTemplateEntity template,
        string userId,
        string executionAgentId,
        ChannelKind channel,
        string? input,
        string? correlationId,
        string? jobId,
        string? workflowResultPlanId,
        CancellationToken cancellationToken, string? chatSessionId = null, string? ownerRunId = null)
    {
        await usageLimitGuard.EnsureNotExceededAsync(userId, cancellationToken);

        if (string.IsNullOrWhiteSpace(executionAgentId))
        {
            throw new InvalidOperationException("executionAgentId is required.");
        }

        var nodes = DelegationPlanTemplateStore.DeserializeNodes(template.NodesJson);
        if (nodes.Count == 0)
        {
            throw new InvalidOperationException("Template has no nodes.");
        }

        var outputNodeIds = DelegationPlanStore.ResolveOutputNodeIds(
            template.OutputNodeIdsJson,
            template.FinalNodeId,
            nodes);
        var runtime = agentConfigResolver.Resolve(executionAgentId);
        var validationError = DelegationPlanValidator.Validate(
            new DelegationPlanSubmission(nodes, template.FinalNodeId, outputNodeIds),
            executionAgentId,
            runtime.DelegationAllowlist);
        if (validationError is not null)
        {
            throw new InvalidOperationException(validationError);
        }

        var planId = Guid.NewGuid().ToString("N");
        var normalizedInput = string.IsNullOrWhiteSpace(input) ? null : input.Trim();
        var entity = new DelegationPlanEntity
        {
            ChatSessionId = chatSessionId,
            PlanId = planId,
            OwnerAgentId = executionAgentId,
            DelegationOwnerAgentId = executionAgentId,
            OwnerUserId = userId,
            OwnerRunId = ownerRunId,
            OwnerToolCallId = null,
            Channel = (int)channel,
            Status = DelegationPlanStatus.Pending.ToString(),
            FinalNodeId = outputNodeIds.Count == 1 ? outputNodeIds[0] : null,
            OutputNodeIdsJson = DelegationPlanStore.SerializeOutputNodeIds(outputNodeIds),
            UserPromptSnapshot = normalizedInput ?? template.Description,
            Input = normalizedInput,
            ResumeAgentId = executionAgentId,
            ResumeCorrelationId = correlationId,
            ResumeJobId = jobId,
            CreatedAt = DateTimeOffset.UtcNow,
            TemplateId = template.TemplateId
        };
        var nodeEntities = nodes.Select(node => new DelegationNodeEntity
        {
            PlanId = planId,
            NodeId = node.NodeId,
            TargetAgentId = node.TargetAgentId,
            Task = node.Task,
            DependsOnJson = DelegationPlanStore.SerializeDependencies(node.DependsOn ?? []),
            ContinueOnFailure = node.ContinueOnFailure,
            IncludeConversationHistory = node.IncludeConversationHistory,
            Status = DelegationNodeStatus.Blocked.ToString()
        }).ToList();

        if (!string.IsNullOrWhiteSpace(workflowResultPlanId))
        {
            await workflowResults.StageRunInputAsync(workflowResultPlanId.Trim(), userId, planId, cancellationToken);
        }

        using (var scope = scopeFactory.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>()
                .CreatePlanAsync(entity, nodeEntities, cancellationToken);
        }

        await planScheduler.TickAsync(planId, cancellationToken);
        return await planBuilder.BuildAsync(planId, cancellationToken)
            ?? throw new InvalidOperationException("Plan creation succeeded but the plan document could not be loaded.");
    }
}

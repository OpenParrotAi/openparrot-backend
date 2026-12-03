using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Delegation;

public sealed class AgentDelegateTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly IDelegationStatusResolver _delegationStatusResolver;
    private readonly IStandaloneDelegationCoordinator? _standaloneDelegationCoordinator;

    public AgentDelegateTool(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        IDelegationStatusResolver delegationStatusResolver,
        IStandaloneDelegationCoordinator? standaloneDelegationCoordinator = null)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _delegationStatusResolver = delegationStatusResolver;
        _standaloneDelegationCoordinator = standaloneDelegationCoordinator;
    }

    public string Name => "agent_delegate";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.UserId))
        {
            throw new InvalidOperationException("Current session user is required for agent delegation.");
        }

        using var args = JsonArgs.Open(context.ArgumentsJson);
        if (args.TryGetElement("planId", out _)
            || args.TryGetElement("nodeId", out _)
            || args.TryGetElement("dependsOn", out _)
            || args.TryGetElement("continueOnFailure", out _))
        {
            throw new ToolUsageException(
                "workflow_arguments_not_allowed",
                ToolExecutionFailureKind.InvalidArguments,
                "Standalone delegation does not accept workflow arguments.",
                recoveryHint: "Retry agent_delegate with only targetAgentId and task, or use agent_delegation_plan_append for an existing workflow.");
        }

        var targetAgentId = args.GetStringOrDefault("targetAgentId")?.Trim();
        var task = args.GetStringOrDefault("task")?.Trim();
        if (string.IsNullOrWhiteSpace(targetAgentId) || string.IsNullOrWhiteSpace(task))
        {
            throw new InvalidOperationException("targetAgentId and task are required for agent delegation.");
        }

        DelegationToolHelpers.EnsureDelegationAllowed(context.AgentId, targetAgentId!, context.AgentConfig);

        var client = _httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        var routeBaseUrl = _config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";
        await DelegationToolHelpers.EnsureTargetAgentExistsAsync(targetAgentId!, client, _config, cancellationToken);

        var delegationId = Guid.NewGuid().ToString("N");
        var childRequest = new AgentRequest(
            AgentId: targetAgentId!,
            UserId: context.UserId,
            Message: task!,
            Channel: context.Channel,
            RequestedAt: DateTimeOffset.UtcNow,
            JobId: context.JobId,
            CorrelationId: delegationId,
            SuppressUserVisibleOutput: true,
            LoadConversationHistory: false,
            DelegationOwnerAgentId: context.DelegationOwnerAgentId ?? context.AgentId,
            WorkflowArtifactPlanId: context.WorkflowArtifactPlanId ?? context.WorkflowPlanId,
            WorkflowArtifactNodeId: context.WorkflowArtifactNodeId ?? context.WorkflowNodeId,
            DelegationParent: new StandaloneDelegationParentContext(
                SourceAgentId: context.AgentId,
                SourceRunId: context.RunId,
                SourceToolCallId: context.ToolCallId,
                SourceMessage: string.IsNullOrWhiteSpace(context.RequestMessage) ? task! : context.RequestMessage,
                SourceCorrelationId: context.CorrelationId,
                SourceJobId: context.JobId,
                SourceWorkflowPlanId: context.WorkflowPlanId,
                SourceWorkflowNodeId: context.WorkflowNodeId,
                SourceSuppressUserVisibleOutput: context.SuppressUserVisibleOutput,
                SourceLoadConversationHistory: context.LoadConversationHistory,
                SourceWorkflowArtifactPlanId: context.WorkflowArtifactPlanId ?? context.WorkflowPlanId,
                SourceWorkflowArtifactNodeId: context.WorkflowArtifactNodeId ?? context.WorkflowNodeId, ChatSessionId: context.ChatSessionId), ChatSessionId: context.ChatSessionId);

        using var enqueueRequest = new HttpRequestMessage(HttpMethod.Post, $"{routeBaseUrl.TrimEnd('/')}/api/route")
        {
            Content = JsonContent.Create(childRequest, options: JsonOptionsSource.Web)
        };
        enqueueRequest.Headers.TryAddWithoutValidation(OpenParrotSecurity.IdempotencyKeyHeader, delegationId);

        using var enqueueResponse = await client.SendAsync(enqueueRequest, cancellationToken);
        if (!enqueueResponse.IsSuccessStatusCode)
        {
            if (enqueueResponse.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException(
                    "Delegation enqueue was forbidden (403). The Identity-issued 'route' service principal requires " +
                    "'route:write'. Configure OpenParrot:Security:Services:route:Scopes on Identity to include it. This is an operator " +
                    "configuration error; retrying agent_delegate will not resolve it.");
            }

            var details = await HttpFailureSanitizer.DescribeAsync(enqueueResponse, cancellationToken);
            throw new InvalidOperationException($"Delegation enqueue failed: {details}");
        }

        var routed = await enqueueResponse.Content.ReadFromJsonAsync<RoutedRequest>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Delegation enqueue response was empty.");

        AgentDelegationStatusDocument status;
        try
        {
            status = await DelegationToolHelpers.WaitForDelegationStatusAsync(_delegationStatusResolver, delegationId, cancellationToken);
        }
        catch (Exception) when (_standaloneDelegationCoordinator is not null && !cancellationToken.IsCancellationRequested)
        {
            // The child is already durably queued. A transient Session status-read failure must not
            // let the parent finalize and orphan the silent result; park it and let reconciliation
            // recover through the persisted standalone-delivery record.
            status = new AgentDelegationStatusDocument(
                delegationId,
                targetAgentId,
                context.UserId,
                Status: "queued",
                CorrelationId: delegationId);
        }
        if (_standaloneDelegationCoordinator is not null)
        {
            var resolution = await _standaloneDelegationCoordinator.ResolveWaitAsync(delegationId, status, cancellationToken);
            status = resolution.Status;
            if (resolution.SuspendParent)
            {
                throw new RunSuspendedForDelegationException(delegationId, targetAgentId!, context.ToolCallId, Name);
            }
        }
        var result = new AgentDelegationEnqueueResult(
            DelegationId: delegationId,
            SourceAgentId: context.AgentId,
            TargetAgentId: targetAgentId!,
            UserId: context.UserId,
            Channel: context.Channel,
            ParentRunId: context.RunId,
            ParentToolCallId: context.ToolCallId,
            QueueRequestId: routed.RequestId,
            QueueName: routed.QueueName,
            EnqueuedAt: routed.EnqueuedAt,
            Status: status.Status,
            ChildRunId: status.ChildRunId,
            FinalText: status.FinalText,
            CompletedAt: status.CompletedAt,
            FailureReason: status.FailureReason);

        return JsonSerializer.Serialize(result, JsonOptionsSource.Web);
    }
}

public sealed class AgentDelegationPlanAppendTool : IBuiltinTool
{
    private const string ExistingPlanGuidance =
        "planId must be the exact opaque 32-character ID returned by an existing delegation plan. " +
        "Use agent_delegation_plan to create a new workflow or agent_delegate for standalone work.";

    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly PlanScheduler? _planScheduler;

    public AgentDelegationPlanAppendTool(
        IServiceScopeFactory? scopeFactory = null,
        PlanScheduler? planScheduler = null)
    {
        _scopeFactory = scopeFactory;
        _planScheduler = planScheduler;
    }

    public string Name => "agent_delegation_plan_append";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.UserId))
        {
            throw new InvalidOperationException("Current session user is required for workflow delegation.");
        }

        using var args = JsonArgs.Open(context.ArgumentsJson);
        var targetAgentId = args.GetStringOrDefault("targetAgentId")?.Trim();
        var task = args.GetStringOrDefault("task")?.Trim();
        var planId = args.GetStringOrDefault("planId")?.Trim();
        if (string.IsNullOrWhiteSpace(targetAgentId) || string.IsNullOrWhiteSpace(task))
        {
            throw new InvalidOperationException("targetAgentId and task are required for workflow delegation.");
        }
        if (string.IsNullOrWhiteSpace(planId) || !Guid.TryParseExact(planId, "N", out _))
        {
            throw new ToolUsageException(
                "invalid_plan_id",
                ToolExecutionFailureKind.InvalidArguments,
                "The workflow delegation plan reference is invalid.",
                argumentPath: "planId",
                recoveryHint: ExistingPlanGuidance);
        }

        DelegationToolHelpers.EnsureDelegationAllowed(context.AgentId, targetAgentId!, context.AgentConfig);
        return await AppendNodeAsync(
            context, context.UserId, targetAgentId!, task!, planId, args, cancellationToken);
    }

    private async Task<string> AppendNodeAsync(
        ToolContext context,
        string userId,
        string targetAgentId,
        string task,
        string planId,
        JsonArgs args,
        CancellationToken cancellationToken)
    {
        if (_scopeFactory is null || _planScheduler is null)
        {
            throw new InvalidOperationException("Plan delegation is not configured.");
        }

        var dependsOn = new List<string>();
        if (args.TryGetElement("dependsOn", out var depsEl) && depsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var dep in depsEl.EnumerateArray())
            {
                if (dep.ValueKind == JsonValueKind.String)
                {
                    var v = dep.GetString();
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        dependsOn.Add(v);
                    }
                }
            }
        }

        var continueOnFailure = args.TryGetElement("continueOnFailure", out var cofEl) && cofEl.ValueKind is JsonValueKind.True;
        var requestedNodeId = args.TryGetElement("nodeId", out var nodeIdEl) && nodeIdEl.ValueKind == JsonValueKind.String
            ? nodeIdEl.GetString()
            : null;

        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();

        var plan = await store.GetPlanAsync(planId, cancellationToken)
            ?? throw new ToolUsageException(
                "delegation_plan_unavailable",
                ToolExecutionFailureKind.InvalidResource,
                "The referenced delegation plan is unavailable.",
                argumentPath: "planId",
                recoveryHint: ExistingPlanGuidance);

        var planStatus = Enum.Parse<DelegationPlanStatus>(plan.Status);
        if (planStatus is DelegationPlanStatus.Completed or DelegationPlanStatus.Failed or DelegationPlanStatus.Cancelled)
        {
            throw new InvalidOperationException($"Plan '{planId}' is already terminal ({plan.Status}); chain delegation is not allowed.");
        }
        if (!string.IsNullOrEmpty(plan.ResumeRunId))
        {
            throw new InvalidOperationException($"Plan '{planId}' already enqueued its resume run; chain delegation is not allowed.");
        }

        var existingNodes = await store.GetNodesAsync(planId, cancellationToken);

        var allowedAgents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            plan.OwnerAgentId
        };
        foreach (var n in existingNodes)
        {
            allowedAgents.Add(n.TargetAgentId);
        }
        if (!allowedAgents.Contains(context.AgentId))
        {
            throw new InvalidOperationException($"Agent '{context.AgentId}' is not part of plan '{planId}' and cannot append nodes to it.");
        }

        var existingNodeIds = existingNodes.Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        var existingNodeNames = existingNodes.Select(n => n.NodeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var dep in dependsOn)
        {
            if (!existingNodeIds.Contains(dep))
            {
                throw new InvalidOperationException($"dependsOn references unknown node '{dep}' in plan '{planId}'.");
            }
        }

        string nodeId;
        if (!string.IsNullOrWhiteSpace(requestedNodeId))
        {
            nodeId = requestedNodeId!;
            var nodeNameError = WorkflowNodeNameValidator.GetNameValidationError(nodeId);
            if (nodeNameError is not null)
            {
                throw new InvalidOperationException(nodeNameError);
            }
            if (existingNodeNames.Contains(nodeId))
            {
                throw new InvalidOperationException($"Node name '{nodeId}' already exists in plan '{planId}' (names are case-insensitive).");
            }
            if (string.Equals(targetAgentId, context.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Node '{nodeId}' targets the calling agent '{context.AgentId}'. Self-delegation is not allowed.");
            }
        }
        else
        {
            nodeId = $"chain-{Guid.NewGuid():N}".Substring(0, 12);
            while (existingNodeNames.Contains(nodeId))
            {
                nodeId = $"chain-{Guid.NewGuid():N}".Substring(0, 12);
            }
        }

        if (existingNodes.Count + 1 > DelegationPlanValidator.MaxNodesPerPlan)
        {
            throw new InvalidOperationException($"Plan '{planId}' has reached the maximum of {DelegationPlanValidator.MaxNodesPerPlan} nodes.");
        }

        var node = new DelegationNodeEntity
        {
            PlanId = planId,
            NodeId = nodeId,
            TargetAgentId = targetAgentId,
            Task = task,
            DependsOnJson = DelegationPlanStore.SerializeDependencies(dependsOn),
            ContinueOnFailure = continueOnFailure,
            Status = DelegationNodeStatus.Blocked.ToString()
        };

        await store.AddNodeAsync(node, cancellationToken);
        await _planScheduler.TickAsync(planId, cancellationToken);

        var refreshed = await store.GetNodesAsync(planId, cancellationToken);
        var current = refreshed.First(n => n.NodeId == nodeId);

        var result = new AgentDelegationEnqueueResult(
            DelegationId: current.DelegationId ?? string.Empty,
            SourceAgentId: context.AgentId,
            TargetAgentId: targetAgentId,
            UserId: userId,
            Channel: context.Channel,
            ParentRunId: context.RunId,
            ParentToolCallId: context.ToolCallId,
            QueueRequestId: string.Empty,
            QueueName: "plan",
            EnqueuedAt: DateTimeOffset.UtcNow,
            Status: current.Status,
            ChildRunId: null,
            FinalText: null,
            CompletedAt: null,
            FailureReason: null,
            PlanId: planId,
            NodeId: nodeId);

        return JsonSerializer.Serialize(result, JsonOptionsSource.Web);
    }
}

public sealed class AgentDelegationStatusTool : IBuiltinTool
{
    private readonly IDelegationStatusResolver _delegationStatusResolver;

    public AgentDelegationStatusTool(IDelegationStatusResolver delegationStatusResolver)
    {
        _delegationStatusResolver = delegationStatusResolver;
    }

    public string Name => "agent_delegation_status";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var delegationId = args.GetStringOrDefault("delegationId") ?? string.Empty;
        var status = await DelegationToolHelpers.WaitForDelegationStatusAsync(_delegationStatusResolver, delegationId, cancellationToken);
        return JsonSerializer.Serialize(status, JsonOptionsSource.Web);
    }
}

public sealed class AgentDelegationPlanTool : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly PlanScheduler? _planScheduler;
    private readonly IDelegationPlanDocumentBuilder _planBuilder;

    public AgentDelegationPlanTool(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        IDelegationPlanDocumentBuilder planBuilder,
        IServiceScopeFactory? scopeFactory = null,
        PlanScheduler? planScheduler = null)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _planBuilder = planBuilder;
        _scopeFactory = scopeFactory;
        _planScheduler = planScheduler;
    }

    public string Name => "agent_delegation_plan";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (_scopeFactory is null || _planScheduler is null)
        {
            throw new InvalidOperationException("Plan delegation is not configured.");
        }
        if (string.IsNullOrWhiteSpace(context.UserId))
        {
            throw new InvalidOperationException("Current session user is required for plan delegation.");
        }

        var submission = JsonSerializer.Deserialize<DelegationPlanSubmission>(
            string.IsNullOrWhiteSpace(context.ArgumentsJson) ? "{}" : context.ArgumentsJson,
            JsonOptionsSource.Web) ?? throw new InvalidOperationException("Plan submission body is empty.");

        var validationError = DelegationPlanValidator.Validate(submission, context.AgentId, context.AgentConfig.DelegationAllowlist);
        if (validationError is not null)
        {
            throw new InvalidOperationException(validationError);
        }

        var outputResolution = DelegationPlanTemplateValidator.ResolveOutputNodes(
            submission.FinalNodeId,
            submission.OutputNodeIds,
            submission.Nodes);
        if (!outputResolution.IsValid)
        {
            throw new InvalidOperationException(outputResolution.Error);
        }

        var client = _httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        foreach (var distinctTarget in submission.Nodes.Select(n => n.TargetAgentId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await DelegationToolHelpers.EnsureTargetAgentExistsAsync(distinctTarget, client, _config, cancellationToken);
        }

        var planId = Guid.NewGuid().ToString("N");
        var planEntity = new DelegationPlanEntity
        {
            ChatSessionId = context.ChatSessionId,
            PlanId = planId,
            OwnerAgentId = context.AgentId,
            DelegationOwnerAgentId = context.DelegationOwnerAgentId ?? context.AgentId,
            OwnerUserId = context.UserId,
            OwnerRunId = context.RunId,
            OwnerToolCallId = context.ToolCallId,
            Channel = (int)context.Channel,
            Status = DelegationPlanStatus.Pending.ToString(),
            FinalNodeId = outputResolution.OutputNodeIds.Count == 1 ? outputResolution.OutputNodeIds[0] : null,
            OutputNodeIdsJson = DelegationPlanStore.SerializeOutputNodeIds(outputResolution.OutputNodeIds),
            UserPromptSnapshot = submission.Nodes.Count == 0 ? string.Empty : DelegationToolHelpers.BuildUserPromptSnapshot(submission),
            CreatedAt = DateTimeOffset.UtcNow
        };

        var nodeEntities = submission.Nodes.Select(n => new DelegationNodeEntity
        {
            PlanId = planId,
            NodeId = n.NodeId,
            TargetAgentId = n.TargetAgentId,
            Task = n.Task,
            DependsOnJson = DelegationPlanStore.SerializeDependencies(n.DependsOn ?? []),
            ContinueOnFailure = n.ContinueOnFailure,
            IncludeConversationHistory = n.IncludeConversationHistory,
            Status = DelegationNodeStatus.Blocked.ToString()
        }).ToList();

        using (var scope = _scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(planEntity, nodeEntities, cancellationToken);
        }

        await _planScheduler.TickAsync(planId, cancellationToken);

        var document = await _planBuilder.BuildAsync(planId, cancellationToken)
            ?? throw new InvalidOperationException("Plan creation succeeded but the plan document could not be loaded.");
        return JsonSerializer.Serialize(document, JsonOptionsSource.Web);
    }
}

public sealed class AgentDelegationPlanStatusTool : IBuiltinTool
{
    private readonly IDelegationPlanDocumentBuilder _planBuilder;

    public AgentDelegationPlanStatusTool(IDelegationPlanDocumentBuilder planBuilder)
    {
        _planBuilder = planBuilder;
    }

    public string Name => "agent_delegation_plan_status";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var planId = args.GetStringOrDefault("planId");
        if (string.IsNullOrWhiteSpace(planId))
        {
            throw new InvalidOperationException("planId is required.");
        }

        var document = await _planBuilder.BuildAsync(planId, cancellationToken);
        if (document is null)
        {
            throw new InvalidOperationException($"Delegation plan '{planId}' not found.");
        }
        return JsonSerializer.Serialize(document, JsonOptionsSource.Web);
    }
}

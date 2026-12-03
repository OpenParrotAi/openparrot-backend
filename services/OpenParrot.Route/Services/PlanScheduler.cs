using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

/// <summary>
/// Pure validator for incoming <see cref="DelegationPlanSubmission"/> payloads. Surfaces a
/// human-readable error string on the first violation; otherwise returns <c>null</c>.
/// </summary>
public static class DelegationPlanValidator
{
    public const int MaxNodesPerPlan = 16;

    public static string? Validate(DelegationPlanSubmission submission, string ownerAgentId, IReadOnlyList<string> delegationAllowlist)
    {
        if (submission.Nodes is null || submission.Nodes.Count == 0)
        {
            return "Plan must contain at least one node.";
        }

        if (submission.Nodes.Count > MaxNodesPerPlan)
        {
            return $"Plan exceeds the maximum of {MaxNodesPerPlan} nodes.";
        }

        var nodeNameError = WorkflowNodeNameValidator.GetNamesValidationError(submission.Nodes);
        if (nodeNameError is not null)
        {
            return nodeNameError;
        }

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in submission.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.TargetAgentId))
            {
                return $"targetAgentId is required for node '{node.NodeId}'.";
            }
            if (string.IsNullOrWhiteSpace(node.Task))
            {
                return $"task is required for node '{node.NodeId}'.";
            }
            nodeIds.Add(node.NodeId);
        }

        var nodeTargetError = DelegationPlanTemplateValidator.GetNodeTargetValidationError(ownerAgentId, submission.Nodes, delegationAllowlist);
        if (nodeTargetError is not null)
        {
            return nodeTargetError;
        }

        // Validate dependency references and detect cycles via Kahn's algorithm.
        var inDegree = submission.Nodes.ToDictionary(n => n.NodeId, _ => 0, StringComparer.Ordinal);
        var adjacency = submission.Nodes.ToDictionary(n => n.NodeId, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var node in submission.Nodes)
        {
            var deps = node.DependsOn ?? [];
            foreach (var dep in deps)
            {
                if (!nodeIds.Contains(dep))
                {
                    return $"Node '{node.NodeId}' depends on unknown node '{dep}'.";
                }
                if (string.Equals(dep, node.NodeId, StringComparison.Ordinal))
                {
                    return $"Node '{node.NodeId}' cannot depend on itself.";
                }
                adjacency[dep].Add(node.NodeId);
                inDegree[node.NodeId]++;
            }
        }

        var queue = new Queue<string>(inDegree.Where(kvp => kvp.Value == 0).Select(kvp => kvp.Key));
        var visited = 0;
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            visited++;
            foreach (var successor in adjacency[current])
            {
                if (--inDegree[successor] == 0)
                {
                    queue.Enqueue(successor);
                }
            }
        }

        if (visited != submission.Nodes.Count)
        {
            return "Plan contains a dependency cycle.";
        }

        var outputResolution = DelegationPlanTemplateValidator.ResolveOutputNodes(
            submission.FinalNodeId,
            submission.OutputNodeIds,
            submission.Nodes);
        if (!outputResolution.IsValid)
        {
            return outputResolution.Error;
        }

        return null;
    }
}

/// <summary>
/// Hosted service that drives delegation plans forward: enqueues ready nodes, transitions plan
/// status, and enqueues the owner-agent resume run once the plan reaches a terminal state.
/// </summary>
public sealed class PlanScheduler(
    IServiceScopeFactory scopeFactory,
    IRunCompletedNotifier notifier,
    IWorkflowArtifactStore artifactStore,
    ILogger<PlanScheduler> logger) : IHostedService, IAsyncDisposable
{
    internal const string FinalUserResponseStartMarker = "<<OPENPARROT_FINAL_USER_RESPONSE>>";
    internal const string FinalUserResponseEndMarker = "<<END_OPENPARROT_FINAL_USER_RESPONSE>>";

    private static readonly JsonSerializerOptions SessionJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private IDisposable? _subscription;
    private CancellationTokenSource? _stoppingCts;
    private Task? _reconcileLoop;
    private readonly WorkflowPromptBuilder _promptBuilder = new(artifactStore, logger);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = notifier.Subscribe(OnRunCompletedAsync);
        _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stoppingToken = _stoppingCts.Token;
        _reconcileLoop = Task.Run(() => RunReconcileLoopAsync(stoppingToken), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _subscription, null)?.Dispose();
        // Stop and container disposal can overlap or run more than once. Only the
        // caller that takes ownership may cancel and dispose this source.
        var stopping = Interlocked.Exchange(ref _stoppingCts, null);
        try
        {
            var cancellation = stopping?.CancelAsync() ?? Task.CompletedTask;
            await Task.WhenAll(cancellation, _reconcileLoop ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            logger.LogWarning("Plan scheduler shutdown exceeded its budget; persisted plans remain for reconciliation.");
        }
        finally { stopping?.Dispose(); }
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    /// <summary>
    /// Public entry point used by the tool layer right after a plan is persisted: triggers an
    /// immediate scheduling tick so root nodes start without waiting for the first event.
    /// </summary>
    public Task TickAsync(string planId, CancellationToken cancellationToken)
        => RunTickInScopeAsync(planId, cancellationToken);

    private async Task OnRunCompletedAsync(RunCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(notification.CorrelationId))
        {
            return;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            var node = await store.GetNodeByDelegationIdAsync(notification.CorrelationId, cancellationToken);
            if (node is null)
            {
                // Not a delegation child run — ignore.
                return;
            }

            var owningPlan = await store.GetPlanAsync(node.PlanId, cancellationToken);
            if (owningPlan is not null
                && Enum.TryParse<DelegationPlanStatus>(owningPlan.Status, out var owningPlanStatus)
                && owningPlanStatus is DelegationPlanStatus.Completed or DelegationPlanStatus.Failed or DelegationPlanStatus.Cancelled)
            {
                // The plan already reached a terminal state (e.g. cancelled while a
                // node's run waited on a user question). A straggler run completion
                // must not flip skipped nodes or record artifacts anymore.
                logger.LogInformation(
                    "Ignoring run completion {RunId} for node {NodeId}: plan {PlanId} is already {PlanStatus}.",
                    notification.RunId, node.NodeId, node.PlanId, owningPlanStatus);
                return;
            }

            var nextStatus = notification.Status == RunStatus.Completed
                ? DelegationNodeStatus.Completed
                : DelegationNodeStatus.Failed;
            var completedAt = DateTimeOffset.UtcNow;
            var transitioned = await store.TryTransitionNodeStatusAsync(
                node.Id,
                expected: ParseStatus(node.Status),
                next: nextStatus,
                mutate: entity =>
                {
                    entity.ChildRunId = notification.RunId;
                    entity.FinalText = notification.FinalText;
                    entity.FailureReason = notification.FailureReason;
                    entity.CompletedAt = completedAt;
                },
                cancellationToken);

            if (transitioned)
            {
                var plan = await store.GetPlanAsync(node.PlanId, cancellationToken);
                if (plan is not null)
                {
                    node.ChildRunId = notification.RunId;
                    node.FinalText = notification.FinalText;
                    node.FailureReason = notification.FailureReason;
                    node.CompletedAt = completedAt;
                    await TryRecordNodeResultAsync(
                        plan,
                        node,
                        nextStatus,
                        notification.FinalText,
                        notification.FailureReason,
                        completedAt,
                        cancellationToken);
                }

                await RunTickAsync(scope.ServiceProvider, node.PlanId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PlanScheduler failed to react to run completion {RunId}.", notification.RunId);
        }
    }

    private async Task RunReconcileLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                using var scope = scopeFactory.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                var plans = await store.ListNonTerminalPlansAsync(cancellationToken);
                foreach (var plan in plans)
                {
                    await RunTickAsync(scope.ServiceProvider, plan.PlanId, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "PlanScheduler reconcile sweep failed.");
            }
        }
    }

    private async Task RunTickInScopeAsync(string planId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        await RunTickAsync(scope.ServiceProvider, planId, cancellationToken);
    }

    private async Task RunTickAsync(IServiceProvider services, string planId, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<IDelegationPlanStore>();
        var queue = services.GetRequiredService<RouteQueue>();

        var plan = await store.GetPlanAsync(planId, cancellationToken);
        if (plan is null)
        {
            return;
        }

        var planStatus = ParsePlanStatus(plan.Status);
        if (planStatus is DelegationPlanStatus.Completed or DelegationPlanStatus.Failed or DelegationPlanStatus.Cancelled)
        {
            return;
        }

        await TryRunArtifactOperationAsync(
            () => artifactStore.EnsurePlanInitializedAsync(plan, cancellationToken),
            "initialize workflow artifacts",
            plan.PlanId);

        var nodes = await store.GetNodesAsync(planId, cancellationToken);
        await RecoverMessageEndedNodesAsync(services, store, queue, plan, nodes, cancellationToken);
        await RecoverQueuedNodesAsync(store, queue, plan, nodes, cancellationToken);
        var statusByNode = nodes.ToDictionary(n => n.NodeId, n => ParseStatus(n.Status), StringComparer.Ordinal);

        // Pass 1: cascade Skipped for nodes whose dependencies have failed (without continueOnFailure).
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var node in nodes)
            {
                var current = statusByNode[node.NodeId];
                if (current != DelegationNodeStatus.Blocked)
                {
                    continue;
                }

                var deps = DelegationPlanStore.DeserializeDependencies(node.DependsOnJson);
                var unmetFailure = deps.Any(d =>
                    statusByNode.TryGetValue(d, out var depStatus)
                    && (depStatus is DelegationNodeStatus.Failed or DelegationNodeStatus.Skipped)
                    && !node.ContinueOnFailure);

                if (unmetFailure)
                {
                    var skippedAt = DateTimeOffset.UtcNow;
                    const string skipReason = "Upstream node failed.";
                    var ok = await store.TryTransitionNodeStatusAsync(
                        node.Id,
                        DelegationNodeStatus.Blocked,
                        DelegationNodeStatus.Skipped,
                        n => { n.CompletedAt = skippedAt; n.FailureReason = skipReason; },
                        cancellationToken);
                    if (ok)
                    {
                        statusByNode[node.NodeId] = DelegationNodeStatus.Skipped;
                        node.Status = DelegationNodeStatus.Skipped.ToString();
                        node.CompletedAt = skippedAt;
                        node.FailureReason = skipReason;
                        await TryRecordNodeResultAsync(
                            plan, node, DelegationNodeStatus.Skipped, null, skipReason, skippedAt, cancellationToken);
                        changed = true;
                    }
                }
            }
        }

        // Pass 2: enqueue ready Blocked nodes (all deps Completed or Skipped+continueOnFailure).
        foreach (var node in nodes)
        {
            if (statusByNode[node.NodeId] != DelegationNodeStatus.Blocked)
            {
                continue;
            }

            var deps = DelegationPlanStore.DeserializeDependencies(node.DependsOnJson);
            var ready = deps.All(d =>
            {
                if (!statusByNode.TryGetValue(d, out var depStatus)) return false;
                return depStatus is DelegationNodeStatus.Completed
                    || (depStatus is DelegationNodeStatus.Failed or DelegationNodeStatus.Skipped && node.ContinueOnFailure);
            });

            if (!ready)
            {
                continue;
            }

            var dependencyTexts = deps
                .Select(d => nodes.FirstOrDefault(x => x.NodeId == d))
                .Where(x => x is not null)
                .Cast<DelegationNodeEntity>()
                .ToList();

            await TryRunArtifactOperationAsync(
                () => artifactStore.PrepareNodeAsync(plan, node, dependencyTexts, cancellationToken),
                $"prepare workflow node '{node.NodeId}' artifacts",
                plan.PlanId);

            var delegationId = Guid.NewGuid().ToString("N");
            var enqueueOk = await store.TryTransitionNodeStatusAsync(
                node.Id,
                DelegationNodeStatus.Blocked,
                DelegationNodeStatus.Queued,
                n =>
                {
                    n.DelegationId = delegationId;
                    n.StartedAt = DateTimeOffset.UtcNow;
                },
                cancellationToken);
            if (!enqueueOk)
            {
                continue;
            }

            node.DelegationId = delegationId;
            node.StartedAt ??= DateTimeOffset.UtcNow;

            var dispatchOutcome = await TryEnqueueNodeAsync(store, queue, plan, node, dependencyTexts, cancellationToken);
            statusByNode[node.NodeId] = dispatchOutcome == NodeDispatchOutcome.Failed
                ? DelegationNodeStatus.Failed
                : DelegationNodeStatus.Queued;

            if (planStatus == DelegationPlanStatus.Pending)
            {
                await store.UpdatePlanStatusAsync(planId, DelegationPlanStatus.Running, null, null, cancellationToken);
                planStatus = DelegationPlanStatus.Running;
            }
        }

        // Pass 3: terminal? Then enqueue the owner-agent resume run.
        if (statusByNode.Values.All(s => s is DelegationNodeStatus.Completed or DelegationNodeStatus.Failed or DelegationNodeStatus.Skipped))
        {
            await CompletePlanAndEnqueueResumeAsync(services, plan, nodes, statusByNode, cancellationToken);
        }
    }

    private async Task RecoverQueuedNodesAsync(
        IDelegationPlanStore store,
        RouteQueue queue,
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes,
        CancellationToken cancellationToken)
    {
        foreach (var node in nodes.Where(node =>
                     ParseStatus(node.Status) == DelegationNodeStatus.Queued
                     && string.IsNullOrWhiteSpace(node.ChildRunId)
                     && !string.IsNullOrWhiteSpace(node.DelegationId)))
        {
            var dependencies = DelegationPlanStore.DeserializeDependencies(node.DependsOnJson)
                .Select(dependencyId => nodes.FirstOrDefault(candidate =>
                    string.Equals(candidate.NodeId, dependencyId, StringComparison.Ordinal)))
                .Where(dependency => dependency is not null)
                .Cast<DelegationNodeEntity>()
                .ToList();

            var outcome = await TryEnqueueNodeAsync(store, queue, plan, node, dependencies, cancellationToken);
            if (outcome == NodeDispatchOutcome.Enqueued)
            {
                logger.LogInformation(
                    "Restored missing dispatch for queued workflow node {PlanId}/{NodeId} using delegation {DelegationId}.",
                    plan.PlanId,
                    node.NodeId,
                    node.DelegationId);
            }
        }
    }

    private async Task<NodeDispatchOutcome> TryEnqueueNodeAsync(
        IDelegationPlanStore store,
        RouteQueue queue,
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        IReadOnlyList<DelegationNodeEntity> dependencies,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(node.DelegationId))
        {
            logger.LogWarning(
                "Workflow node {PlanId}/{NodeId} is queued without a delegation id and cannot be dispatched.",
                plan.PlanId,
                node.NodeId);
            return NodeDispatchOutcome.RetryPending;
        }

        try
        {
            var enqueueResult = await queue.EnqueueAsync(new AgentRequest(
                AgentId: node.TargetAgentId,
                UserId: plan.OwnerUserId,
                Message: RenderNodeMessage(node, dependencies, plan.Input),
                Channel: (ChannelKind)plan.Channel,
                RequestedAt: DateTimeOffset.UtcNow,
                CorrelationId: node.DelegationId,
                SuppressUserVisibleOutput: true,
                LoadConversationHistory: node.IncludeConversationHistory,
                WorkflowPlanId: plan.PlanId,
                WorkflowNodeId: node.NodeId,
                WorkflowArtifactPlanId: plan.PlanId,
                WorkflowArtifactNodeId: node.NodeId,
                DelegationOwnerAgentId: plan.DelegationOwnerAgentId ?? plan.OwnerAgentId, ChatSessionId: plan.ChatSessionId), cancellationToken);

            if (enqueueResult.IsDuplicate)
            {
                logger.LogDebug(
                    "Workflow node {PlanId}/{NodeId} dispatch was already durably recorded for delegation {DelegationId}.",
                    plan.PlanId,
                    node.NodeId,
                    node.DelegationId);
                return NodeDispatchOutcome.AlreadyDispatched;
            }

            return NodeDispatchOutcome.Enqueued;
        }
        catch (UsageLimitExceededException ex)
        {
            var failedAt = DateTimeOffset.UtcNow;
            var failureReason = UsageLimitExceededException.BuildDetail(ex.Status);
            var failed = await store.TryTransitionNodeStatusAsync(
                node.Id,
                DelegationNodeStatus.Queued,
                DelegationNodeStatus.Failed,
                entity =>
                {
                    entity.FailureReason = failureReason;
                    entity.CompletedAt = failedAt;
                },
                cancellationToken);
            if (!failed)
            {
                return NodeDispatchOutcome.RetryPending;
            }

            node.Status = DelegationNodeStatus.Failed.ToString();
            node.FailureReason = failureReason;
            node.CompletedAt = failedAt;
            await TryRecordNodeResultAsync(
                plan, node, DelegationNodeStatus.Failed, null, failureReason, failedAt, cancellationToken);
            logger.LogInformation(
                "Workflow node {PlanId}/{NodeId} was failed because the owner user usage limit was reached.",
                plan.PlanId,
                node.NodeId);
            return NodeDispatchOutcome.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Queued is the durable outbox state. Reconciliation retries with the same
            // delegation id, and RouteQueue's idempotency record prevents duplicate work if
            // the original transaction committed but its acknowledgement was lost.
            logger.LogWarning(
                ex,
                "Dispatching workflow node {PlanId}/{NodeId} failed; it remains queued for idempotent reconciliation.",
                plan.PlanId,
                node.NodeId);
            return NodeDispatchOutcome.RetryPending;
        }
    }

    private Task TryRecordNodeResultAsync(
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        DelegationNodeStatus status,
        string? finalText,
        string? failureReason,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
        => TryRunArtifactOperationAsync(
            () => artifactStore.RecordNodeResultAsync(
                plan, node, status, finalText, failureReason, completedAt, cancellationToken),
            $"record workflow node '{node.NodeId}' result",
            plan.PlanId);

    private async Task TryRunArtifactOperationAsync(
        Func<Task> operation,
        string operationName,
        string planId)
    {
        try
        {
            await operation();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Failed to {OperationName} for plan {PlanId}; workflow control flow will continue without that artifact update.",
                operationName,
                planId);
        }
    }

    private enum NodeDispatchOutcome
    {
        Enqueued,
        AlreadyDispatched,
        RetryPending,
        Failed
    }

    private async Task RecoverMessageEndedNodesAsync(
        IServiceProvider services,
        IDelegationPlanStore store,
        RouteQueue queue,
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes,
        CancellationToken cancellationToken)
    {
        var httpClientFactory = services.GetService<IHttpClientFactory>();
        var config = services.GetService<IConfiguration>();
        if (httpClientFactory is null || config is null) return;
        var runtimeConfigResolver = services.GetService<AgentRuntimeConfigResolver>();
        var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
        foreach (var node in nodes.Where(n => ParseStatus(n.Status) == DelegationNodeStatus.Running
                                              && n.MessageRecoveryAttemptCount <= 1
                                              && !string.IsNullOrWhiteSpace(n.ChildRunId)
                                              && !string.IsNullOrWhiteSpace(n.DelegationId)))
        {
            var fallbackClaimed = false;
            var recoverySourceRunId = node.MessageRecoverySourceRunId ?? node.ChildRunId!;
            try
            {
                var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
                using var runResponse = await client.GetAsync($"{sessionBaseUrl}/api/runs/{Uri.EscapeDataString(node.ChildRunId!)}", cancellationToken);
                if (!runResponse.IsSuccessStatusCode) continue;
                var run = await runResponse.Content.ReadFromJsonAsync<Run>(SessionJsonOptions, cancellationToken: cancellationToken);
                if (run?.Status != RunStatus.Running) continue;

                var steps = new List<RunStep>();
                string? cursor = null;
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                var stepsAvailable = true;
                do
                {
                    var query = cursor is null ? string.Empty : $"?cursor={Uri.EscapeDataString(cursor)}";
                    using var stepsResponse = await client.GetAsync($"{sessionBaseUrl}/api/runs/{Uri.EscapeDataString(node.ChildRunId!)}/steps{query}", cancellationToken);
                    if (!stepsResponse.IsSuccessStatusCode)
                    {
                        stepsAvailable = false;
                        break;
                    }

                    var page = await stepsResponse.Content.ReadFromJsonAsync<CursorPage<RunStep>>(SessionJsonOptions, cancellationToken: cancellationToken);
                    if (page is null)
                    {
                        stepsAvailable = false;
                        break;
                    }

                    steps.AddRange(page.Items);
                    cursor = page.NextCursor;
                    if (cursor is not null && !seenCursors.Add(cursor))
                    {
                        stepsAvailable = false;
                        break;
                    }
                }
                while (cursor is not null);

                if (!stepsAvailable) continue;
                var last = steps.OrderBy(step => step.StepOrder).LastOrDefault();
                if (last?.StepType != RunStepType.ModelResponse || last.CompletedAt is null || DateTimeOffset.UtcNow - last.CompletedAt < TimeSpan.FromSeconds(15)) continue;
                if (!TryGetTerminalMessage(last.Output, out var message)) continue;

                if (node.MessageRecoveryAttemptCount == 1)
                {
                    // The recovery request has not started yet. Keep the original run as the
                    // child association until the worker creates its replacement run; otherwise
                    // a fast second reconciliation tick would turn one recovery into a question.
                    if (string.Equals(node.ChildRunId, node.MessageRecoverySourceRunId, StringComparison.Ordinal)) continue;
                    fallbackClaimed = await store.TryAdvanceMessageRecoveryAsync(node.Id, recoverySourceRunId, expectedAttempt: 1, cancellationToken);
                    if (!fallbackClaimed) continue;
                    var askingAgentDisplayName = runtimeConfigResolver?.Resolve(node.TargetAgentId).DisplayName
                        ?? node.TargetAgentId;
                    await SuspendMessageEndedNodeAsync(client, sessionBaseUrl, store, plan, node, message, askingAgentDisplayName, cancellationToken);
                    continue;
                }

                var idempotencyKey = $"workflow-message-recovery:{node.DelegationId}:{node.ChildRunId}";
                var dependencies = DelegationPlanStore.DeserializeDependencies(node.DependsOnJson)
                    .Select(dependencyId => nodes.FirstOrDefault(candidate =>
                        string.Equals(candidate.NodeId, dependencyId, StringComparison.Ordinal)))
                    .Where(dependency => dependency is not null)
                    .Cast<DelegationNodeEntity>()
                    .ToArray();
                await queue.EnqueueAsync(new AgentRequest(
                    AgentId: node.TargetAgentId,
                    UserId: plan.OwnerUserId,
                    Message: _promptBuilder.RenderRecoveryMessage(node, dependencies, plan.Input, message),
                    Channel: (ChannelKind)plan.Channel,
                    RequestedAt: DateTimeOffset.UtcNow,
                    CorrelationId: node.DelegationId,
                    SuppressUserVisibleOutput: true,
                    LoadConversationHistory: node.IncludeConversationHistory,
                    WorkflowPlanId: plan.PlanId,
                    WorkflowNodeId: node.NodeId,
                    WorkflowArtifactPlanId: plan.PlanId,
                    WorkflowArtifactNodeId: node.NodeId,
                    DelegationOwnerAgentId: plan.DelegationOwnerAgentId ?? plan.OwnerAgentId, ChatSessionId: plan.ChatSessionId), idempotencyKey, cancellationToken);
                await store.TryAdvanceMessageRecoveryAsync(node.Id, node.ChildRunId!, expectedAttempt: 0, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (fallbackClaimed)
                {
                    await store.ResetMessageRecoveryFallbackAsync(node.Id, recoverySourceRunId, CancellationToken.None);
                }
                logger.LogWarning(ex, "Failed to recover message-ended workflow node {PlanId}/{NodeId}.", plan.PlanId, node.NodeId);
            }
        }
    }

    private static bool TryGetTerminalMessage(string? output, out string message)
    {
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(output)) return false;
        try
        {
            using var document = JsonDocument.Parse(output);
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) return false;
            var last = items[items.GetArrayLength() - 1];
            if (!last.TryGetProperty("type", out var type) || !string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase)) return false;
            if (!last.TryGetProperty("text", out var text)) return false;
            message = text.GetString()?.Trim() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(message);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task SuspendMessageEndedNodeAsync(
        HttpClient client,
        string sessionBaseUrl,
        IDelegationPlanStore store,
        DelegationPlanEntity plan,
        DelegationNodeEntity node,
        string message,
        string askingAgentDisplayName,
        CancellationToken cancellationToken)
    {
        var questionId = Guid.NewGuid().ToString("N");
        var question = message.Length <= 1024 ? message : message[..1023] + "…";
        using var createResponse = await client.PostAsJsonAsync($"{sessionBaseUrl}/api/questions", new PendingQuestionCreate(
            QuestionId: questionId,
            RunId: node.ChildRunId!,
            ToolCallId: $"workflow-message-recovery-{node.NodeId}",
            AgentId: node.TargetAgentId,
            UserId: plan.OwnerUserId,
            Channel: (ChannelKind)plan.Channel,
            Questions: [new QuestionDescriptor("Workflow input", question, "open", null, AllowCustom: true)],
            CorrelationId: node.DelegationId,
            WorkflowPlanId: plan.PlanId,
            WorkflowNodeId: node.NodeId,
            OwnerAgentId: plan.DelegationOwnerAgentId ?? plan.OwnerAgentId,
            AskingAgentDisplayName: askingAgentDisplayName), cancellationToken);
        createResponse.EnsureSuccessStatusCode();

        using var suspendResponse = await client.PostAsync($"{sessionBaseUrl}/api/questions/{Uri.EscapeDataString(questionId)}/suspend", content: null, cancellationToken);
        suspendResponse.EnsureSuccessStatusCode();
        using var runResponse = await client.PutAsJsonAsync($"{sessionBaseUrl}/api/runs/{Uri.EscapeDataString(node.ChildRunId!)}", new RunUpdate(RunStatus.WaitingForInput), cancellationToken);
        runResponse.EnsureSuccessStatusCode();
        await store.MarkNodeWaitingForInputAsync(node.DelegationId!, node.ChildRunId!, cancellationToken);
    }

    private async Task CompletePlanAndEnqueueResumeAsync(
        IServiceProvider services,
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes,
        IReadOnlyDictionary<string, DelegationNodeStatus> statusByNode,
        CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<IDelegationPlanStore>();
        var queue = services.GetRequiredService<RouteQueue>();

        var resumeId = Guid.NewGuid().ToString("N");
        var claimed = await store.TryClaimResumeRunAsync(plan.PlanId, resumeId, cancellationToken);
        if (!claimed)
        {
            // Another worker (or a previous tick) already enqueued the resume run.
            return;
        }

        var anyFailed = statusByNode.Values.Any(s => s is DelegationNodeStatus.Failed or DelegationNodeStatus.Skipped);
        var finalStatus = anyFailed ? DelegationPlanStatus.Failed : DelegationPlanStatus.Completed;
        await store.UpdatePlanStatusAsync(
            plan.PlanId,
            finalStatus,
            anyFailed ? "One or more plan nodes failed or were skipped." : null,
            DateTimeOffset.UtcNow,
            cancellationToken);

        // Publish only the user-facing output snapshot. The source artifact tree stays private
        // and may later be removed by Route retention. A publication failure must not strand
        // the terminal workflow before its owner can receive the final resume message.
        var resultStore = services.GetService<IWorkflowResultStore>();
        if (resultStore is not null)
        {
            try
            {
                await resultStore.PublishAsync(plan.PlanId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to publish workflow result snapshot for terminal plan {PlanId}.", plan.PlanId);
            }
        }

        await EmitPlanNotificationAsync(services, plan, finalStatus, anyFailed, cancellationToken);

        var message = RenderResumeMessage(plan, nodes, statusByNode, finalStatus);
        try
        {
            await queue.EnqueueAsync(new AgentRequest(
                AgentId: plan.ResumeAgentId ?? plan.OwnerAgentId,
                UserId: plan.OwnerUserId,
                Message: message,
                Channel: (ChannelKind)plan.Channel,
                RequestedAt: DateTimeOffset.UtcNow,
                JobId: plan.ResumeJobId,
                CorrelationId: plan.ResumeCorrelationId ?? plan.PlanId,
                PersistRequestMessageToSession: false,
                DelegationOwnerAgentId: plan.DelegationOwnerAgentId ?? plan.OwnerAgentId,
                WorkflowArtifactPlanId: plan.PlanId, ChatSessionId: plan.ChatSessionId), cancellationToken);
        }
        catch (UsageLimitExceededException ex)
        {
            logger.LogInformation(
                "Workflow plan {PlanId} reached terminal state but resume run for owner {OwnerAgentId} was blocked by usage limit: {Reason}",
                plan.PlanId,
                plan.OwnerAgentId,
                UsageLimitExceededException.BuildDetail(ex.Status));
            return;
        }

        if (plan.ChatSessionId is not null)
        {
            var db = services.GetRequiredService<RouteDbContext>();
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                db.DelegationPlans.Where(x => x.PlanId == plan.PlanId),
                setters => setters.SetProperty(x => x.ResumeEnqueuedAt, DateTimeOffset.UtcNow), cancellationToken);
            if (plan.OwnerRunId is not null)
                await services.GetRequiredService<ChatSessionClient>().CompleteSuspendedRunAsync(plan.OwnerRunId, cancellationToken);
        }

        logger.LogInformation(
            "Plan {PlanId} reached terminal state {Status}; resume run for owner {OwnerAgentId} enqueued.",
            plan.PlanId, finalStatus, plan.OwnerAgentId);
    }

    private async Task EmitPlanNotificationAsync(
        IServiceProvider services,
        DelegationPlanEntity plan,
        DelegationPlanStatus finalStatus,
        bool anyFailed,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(plan.OwnerUserId))
        {
            return;
        }

        var httpClientFactory = services.GetService<IHttpClientFactory>();
        if (httpClientFactory is null)
        {
            return;
        }

        try
        {
            var config = services.GetRequiredService<IConfiguration>();
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            var title = anyFailed ? "Workflow failed" : "Workflow completed";
            var message = anyFailed
                ? $"Workflow plan {plan.PlanId} finished with failed or skipped steps."
                : $"Workflow plan {plan.PlanId} completed successfully.";

            using var response = await client.PostAsJsonAsync(
                $"{sessionBaseUrl}/api/notifications",
                new UserNotificationCreate(
                    UserId: plan.OwnerUserId,
                    Source: "workflow",
                    Severity: anyFailed ? "error" : "success",
                    Title: title,
                    Message: message,
                    AgentId: plan.OwnerAgentId,
                    PlanId: plan.PlanId,
                    TemplateId: plan.TemplateId),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Notification emission for workflow plan {PlanId} returned HTTP {StatusCode}.", plan.PlanId, (int)response.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to emit notification for workflow plan {PlanId}.", plan.PlanId);
        }
    }

    internal string RenderNodeMessage(DelegationNodeEntity node, IReadOnlyList<DelegationNodeEntity> dependencies, string? input = null)
        => _promptBuilder.RenderNodeMessage(node, dependencies, input);


    internal string RenderResumeMessage(
        DelegationPlanEntity plan,
        IReadOnlyList<DelegationNodeEntity> nodes,
        IReadOnlyDictionary<string, DelegationNodeStatus> statusByNode,
        DelegationPlanStatus finalStatus)
        => _promptBuilder.RenderResumeMessage(plan, nodes, statusByNode, finalStatus);

    private static DelegationNodeStatus ParseStatus(string raw)
        => Enum.TryParse<DelegationNodeStatus>(raw, ignoreCase: true, out var parsed)
            ? parsed
            : DelegationNodeStatus.Blocked;

    private static DelegationPlanStatus ParsePlanStatus(string raw)
        => Enum.TryParse<DelegationPlanStatus>(raw, ignoreCase: true, out var parsed)
            ? parsed
            : DelegationPlanStatus.Pending;
}

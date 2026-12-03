using System.Collections.Concurrent;
using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public sealed class RouteWorkerService(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    AgentRuntimeConfigResolver agentRuntimeConfigResolver,
    IAgentRunOrchestrator agentRunOrchestrator,
    ILogger<RouteWorkerService> logger,
    RouteUsageLimitGuard? usageLimitGuard = null,
    IStandaloneDelegationCoordinator? standaloneDelegationCoordinator = null,
    IRunCompletedNotifier? runCompletedNotifier = null,
    HistoryCompressionProcessor? historyCompressionProcessor = null, RouteExecutionContext? executionContext = null,
    IUserLifecycleClient? userLifecycle = null) : BackgroundService
{
    private readonly ConcurrentDictionary<int, CancellationTokenSource> activeProcessing = new();

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        var shutdownDrainTimeout = GetShutdownDrainTimeout();
        var stopTask = base.StopAsync(cancellationToken);
        var completedTask = await Task.WhenAny(stopTask, Task.Delay(shutdownDrainTimeout, CancellationToken.None));

        if (completedTask != stopTask)
        {
            logger.LogWarning(
                "Route worker shutdown drain timed out after {ShutdownDrainTimeout}. Cancelling {ActiveWorkerCount} in-flight worker(s).",
                shutdownDrainTimeout,
                activeProcessing.Count);

            foreach (var cancellationSource in activeProcessing.Values)
            {
                cancellationSource.Cancel();
            }
        }

        try { await stopTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken); }
        catch (TimeoutException) { logger.LogWarning("Route shutdown cleanup exceeded its budget; durable claims will be recovered on restart."); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
        var connectBaseUrl = config["OpenParrot:ConnectBaseUrl"] ?? "http://localhost:5091";
        var workerCount = int.TryParse(config["OpenParrot:RouteWorker:WorkerCount"], out var parsedWorkerCount)
            ? Math.Max(1, parsedWorkerCount)
            : 1;
        var maxRetries = int.TryParse(config["OpenParrot:RouteWorker:MaxRetries"], out var parsedMaxRetries)
            ? Math.Max(0, parsedMaxRetries)
            : 3;
        var retryDelayMs = int.TryParse(config["OpenParrot:RouteWorker:RetryDelayMs"], out var parsedRetryDelayMs)
            ? Math.Max(0, parsedRetryDelayMs)
            : 1500;

        var workerTasks = Enumerable.Range(0, workerCount)
            .Select(workerIndex => RunWorkerLoopAsync(workerIndex, sessionBaseUrl, connectBaseUrl, maxRetries, retryDelayMs, stoppingToken))
            .ToArray();

        await Task.WhenAll(workerTasks);
    }

    private async Task RunWorkerLoopAsync(
        int workerIndex,
        string sessionBaseUrl,
        string connectBaseUrl,
        int maxRetries,
        int retryDelayMs,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (executionContext?.HasPendingReconciliation == true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);
                    continue;
                }
                using var scope = scopeFactory.CreateScope();
                var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
                var workItem = await queue.DequeueNextAnyAsync(stoppingToken);

                if (workItem is null)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);
                    continue;
                }

                var request = workItem.Request;
                var acknowledged = false;
                using var executionScope = executionContext?.Begin(workItem.QueueItemId);
                using var cleanupBudget = new CancellationTokenSource();
                using var processingCancellationTokenSource = new CancellationTokenSource();
                activeProcessing[workerIndex] = processingCancellationTokenSource;
                using var lifecycleWatch = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var lifecycleTask = WatchAccountAsync(request.UserId, request.AgentId, processingCancellationTokenSource, lifecycleWatch.Token);

                try
                {
                    if (!await MayProcessAsync(request.UserId, request.AgentId, processingCancellationTokenSource.Token))
                    {
                        await queue.MarkExecutionCompletedAsync(workItem.QueueItemId, stoppingToken);
                        acknowledged = true;
                        continue;
                    }
                    if (usageLimitGuard is not null)
                    {
                        await usageLimitGuard.EnsureNotExceededAsync(request, processingCancellationTokenSource.Token);
                    }

                    var agentConfig = agentRuntimeConfigResolver.Resolve(request.AgentId);
                    AgentRunOutcome? runOutcome = null;
                    if (request.Purpose == AgentRequestPurpose.HistoryCompression)
                    {
                        if (historyCompressionProcessor is null)
                        {
                            throw new InvalidOperationException("History-compression processing is unavailable.");
                        }
                        await historyCompressionProcessor.ProcessAsync(request, agentConfig, processingCancellationTokenSource.Token);
                    }
                    else
                    {
                        runOutcome = await agentRunOrchestrator.ExecuteAsync(request, agentConfig, processingCancellationTokenSource.Token);
                    }

                    cleanupBudget.CancelAfter(TimeSpan.FromSeconds(10));
                    await queue.MarkExecutionCompletedAsync(workItem.QueueItemId, cleanupBudget.Token);
                    if (request.Purpose == AgentRequestPurpose.HistoryCompression && !string.IsNullOrWhiteSpace(request.HistoryCompressionOperationId))
                        await queue.ReleaseCompressionGateAsync(request.HistoryCompressionOperationId, cleanupBudget.Token);
                    acknowledged = true;
                    var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
                    var auditUrl = $"{sessionBaseUrl.TrimEnd('/')}/api/audit/events";
                    cleanupBudget.CancelAfter(TimeSpan.FromSeconds(10));
                    var cleanupCancellationToken = cleanupBudget.Token;
                    await client.PostAsJsonAsync(auditUrl, new AuditEvent(
                        EventId: Guid.NewGuid().ToString("N"),
                        Service: "OpenParrot.Route.Worker",
                        Scope: "worker:process",
                        Action: "ProcessQueuedRun",
                        AgentId: request.AgentId,
                        UserId: request.UserId,
                        Status: runOutcome?.Status switch
                        {
                            RunStatus.Completed => "success",
                            RunStatus.WaitingForInput or RunStatus.WaitingForTool => "suspended",
                            null when request.Purpose == AgentRequestPurpose.HistoryCompression => "success",
                            _ => "failed"
                        },
                        Details: $"runId={runOutcome?.RunId}; purpose={request.Purpose}; attempt={workItem.AttemptCount + 1}; status={runOutcome?.Status}; worker={workerIndex}",
                        Timestamp: DateTimeOffset.UtcNow,
                        RunId: runOutcome?.RunId), cleanupCancellationToken);
                    if (request.Purpose == AgentRequestPurpose.HistoryCompression
                        && !string.IsNullOrWhiteSpace(request.HistoryCompressionOperationId))
                    {
                        await queue.ReleaseCompressionGateAsync(request.HistoryCompressionOperationId, cleanupCancellationToken);
                    }
                }
                catch (UsageLimitExceededException usageLimitEx)
                {
                    var sessionClient = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
                    cleanupBudget.CancelAfter(TimeSpan.FromSeconds(10));
                    var cleanupCancellationToken = cleanupBudget.Token;

                    await sessionClient.PostAsJsonAsync($"{sessionBaseUrl.TrimEnd('/')}/api/audit/events", new AuditEvent(
                        EventId: Guid.NewGuid().ToString("N"),
                        Service: "OpenParrot.Route.Worker",
                        Scope: "worker:usage-limit",
                        Action: "BlockQueuedRun",
                        AgentId: request.AgentId,
                        UserId: request.UserId,
                        Status: "blocked",
                        Details: UsageLimitExceededException.BuildDetail(usageLimitEx.Status),
                        Timestamp: DateTimeOffset.UtcNow), cleanupCancellationToken);

                    if (!string.IsNullOrWhiteSpace(request.CorrelationId))
                    {
                        await FailCorrelatedTaskAsync(sessionClient, sessionBaseUrl, request.CorrelationId,
                            "Usage limit reached. Processing will resume after the monthly limit resets or an admin resets it.",
                            cleanupCancellationToken);
                    }

                    await MarkWorkflowNodeUsageLimitFailedAsync(scope.ServiceProvider, request, usageLimitEx, cleanupCancellationToken);
                    if (standaloneDelegationCoordinator is not null)
                    {
                        await standaloneDelegationCoordinator.RecordTerminalFailureAsync(
                            request.CorrelationId,
                            UsageLimitExceededException.BuildDetail(usageLimitEx.Status),
                            cleanupCancellationToken);
                    }

                    logger.LogInformation(
                        "Route worker blocked queued request for user {UserId} and agent {AgentId} because the usage limit was reached.",
                        request.UserId,
                        request.AgentId);

                    if (request.Purpose == AgentRequestPurpose.HistoryCompression && historyCompressionProcessor is not null)
                    {
                        await historyCompressionProcessor.MarkFailedAsync(
                            request,
                            "usage_limit_exceeded",
                            "The usage limit was reached. Chat history was not changed.",
                            false,
                            cleanupCancellationToken);
                        if (!string.IsNullOrWhiteSpace(request.HistoryCompressionOperationId))
                        {
                            await queue.ReleaseCompressionGateAsync(request.HistoryCompressionOperationId, cleanupCancellationToken);
                        }
                    }
                    acknowledged = true;
                }
                catch (Exception processingEx) when (acknowledged)
                {
                    logger.LogWarning(processingEx, "Route post-processing failed after execution; the run will not be repeated.");
                }
                catch (Exception processingEx)
                {
                    cleanupBudget.CancelAfter(TimeSpan.FromSeconds(10));
                    if (await queue.IsExecutionCompletedAsync(workItem.QueueItemId, cleanupBudget.Token))
                    {
                        acknowledged = true;
                        logger.LogWarning(processingEx, "Route finalization failed after a persisted outcome; the run will not be repeated.");
                        continue;
                    }
                    // The input belongs to the submission, not each provider attempt. Preserve
                    // this flag in retries and dead letters so replay does not append it again.
                    if (processingEx is AgentRunAttemptFailedException { RequestMessagePersisted: true })
                    {
                        workItem = workItem with
                        {
                            Request = request with { PersistRequestMessageToSession = false }
                        };
                    }
                    var nextAttempt = workItem.AttemptCount + 1;
                    var sessionClient = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
                    var auditUrl = $"{sessionBaseUrl.TrimEnd('/')}/api/audit/events";
                    cleanupBudget.CancelAfter(TimeSpan.FromSeconds(10));
                    var cleanupCancellationToken = cleanupBudget.Token;

                    var canRetry = !processingCancellationTokenSource.IsCancellationRequested && processingEx is AgentRunAttemptFailedException attempt
                        ? attempt.CanRetry
                        : false;
                    if (canRetry && nextAttempt <= maxRetries)
                    {
                        await queue.RequeueAsync(workItem, cleanupCancellationToken);
                        acknowledged = true;

                        await sessionClient.PostAsJsonAsync(auditUrl, new AuditEvent(
                            EventId: Guid.NewGuid().ToString("N"),
                            Service: "OpenParrot.Route.Worker",
                            Scope: "worker:retry",
                            Action: "RequeueFailedRequest",
                            AgentId: request.AgentId,
                            UserId: request.UserId,
                            Status: "retry",
                            Details: $"attempt={nextAttempt}/{maxRetries}; error={processingEx.Message}; worker={workerIndex}",
                            Timestamp: DateTimeOffset.UtcNow), cleanupCancellationToken);

                        logger.LogWarning(processingEx,
                            "Route worker failed for agent {AgentId} (attempt {Attempt}/{MaxRetries}), request re-queued.",
                            request.AgentId,
                            nextAttempt,
                            maxRetries);

                        if (retryDelayMs > 0 && !stoppingToken.IsCancellationRequested)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(retryDelayMs), stoppingToken);
                        }
                    }
                    else
                    {
                        var terminalFailureReason = processingEx is AgentRunAttemptFailedException attemptFailure
                            ? attemptFailure.FailureReason
                            : processingEx.Message;
                        await queue.MoveToDeadLetterAsync(workItem, terminalFailureReason, cleanupCancellationToken);

                        if (request.Purpose == AgentRequestPurpose.HistoryCompression && historyCompressionProcessor is not null)
                        {
                            await historyCompressionProcessor.MarkFailedAsync(
                                request,
                                "compression_failed",
                                "Compression failed after several attempts. Chat history was not changed.",
                                false,
                                cleanupCancellationToken);
                            if (!string.IsNullOrWhiteSpace(request.HistoryCompressionOperationId))
                            {
                                await queue.ReleaseCompressionGateAsync(request.HistoryCompressionOperationId, cleanupCancellationToken);
                            }
                        }

                        if (processingEx is AgentRunAttemptFailedException failedAttempt)
                        {
                            await TryFinalizeDeadLetteredRunAsync(
                                sessionClient,
                                sessionBaseUrl,
                                failedAttempt,
                                cleanupCancellationToken);
                        }

                        if (request.Purpose == AgentRequestPurpose.Conversation
                            && !request.SuppressUserVisibleOutput)
                        {
                            await TryStoreDeadLetterFailureMessageAsync(
                                sessionClient,
                                sessionBaseUrl,
                                request,
                                processingEx as AgentRunAttemptFailedException,
                                cleanupCancellationToken);
                        }

                        await sessionClient.PostAsJsonAsync(auditUrl, new AuditEvent(
                            EventId: Guid.NewGuid().ToString("N"),
                            Service: "OpenParrot.Route.Worker",
                            Scope: "worker:deadletter",
                            Action: "MoveToDeadLetter",
                            AgentId: request.AgentId,
                            UserId: request.UserId,
                            Status: "deadletter",
                            Details: $"attempt={nextAttempt}; error={terminalFailureReason}; worker={workerIndex}",
                            Timestamp: DateTimeOffset.UtcNow), cleanupCancellationToken);

                        if (!string.IsNullOrWhiteSpace(request.CorrelationId))
                        {
                            await FailCorrelatedTaskAsync(sessionClient, sessionBaseUrl, request.CorrelationId,
                                terminalFailureReason, cleanupCancellationToken);
                        }

                        if (runCompletedNotifier is not null
                            && processingEx is AgentRunAttemptFailedException terminalAttempt)
                        {
                            runCompletedNotifier.Publish(new RunCompletedNotification(
                                RunId: terminalAttempt.RunId,
                                AgentId: request.AgentId,
                                CorrelationId: request.CorrelationId,
                                Status: RunStatus.DeadLettered,
                                FinalText: string.Empty,
                                FailureReason: terminalFailureReason));
                        }

                        if (standaloneDelegationCoordinator is not null)
                        {
                            await standaloneDelegationCoordinator.RecordTerminalFailureAsync(
                                request.CorrelationId,
                                terminalFailureReason,
                                cleanupCancellationToken);
                        }

                        acknowledged = true;
                        logger.LogError(processingEx,
                            "Route worker moved request for agent {AgentId} to dead letter after {Attempts} attempts.",
                            request.AgentId,
                            nextAttempt);
                    }
                }
                finally
                {
                    lifecycleWatch.Cancel();
                    await lifecycleTask;
                    activeProcessing.TryRemove(workerIndex, out _);
                    using var acknowledgementBudget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try
                    {
                        if (acknowledged) await queue.CompleteChatActivityAsync(workItem.QueueItemId, acknowledgementBudget.Token);
                        else await queue.ReleaseClaimForReconciliationAsync(workItem.QueueItemId, acknowledgementBudget.Token);
                    }
                    catch
                    {
                        // Execution has ended, even when the database cannot record that fact.
                        // Recovery can reconcile this generation after connectivity returns.
                        executionContext?.RequireReconciliation(workItem.QueueItemId);
                        throw;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Route worker {WorkerIndex} failed while processing a queued request.", workerIndex);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task<bool> MayProcessAsync(string userId, string agentId, CancellationToken ct)
    {
        if (userLifecycle is null) return true;
        if (!await userLifecycle.IsActiveAsync(userId, ct)) return false;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenParrot.Route.Data.RouteDbContext>();
        var userHash = OpenParrot.Shared.Data.UserErasureFence.Hash(userId);
        var agentHash = OpenParrot.Shared.Data.UserErasureFence.Hash($"AgentId:{agentId}");
        return !await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(
            db.Set<OpenParrot.Shared.Data.UserErasureTombstone>(), x => x.UserIdHash == userHash || x.UserIdHash == agentHash, ct);
    }

    private async Task WatchAccountAsync(string userId, string agentId, CancellationTokenSource processing, CancellationToken ct)
    {
        if (userLifecycle is null) return;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                if (await MayProcessAsync(userId, agentId, ct)) continue;
                processing.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("Account lifecycle verification failed with {ExceptionType}; processing is cancelled.", ex.GetType().Name);
            processing.Cancel();
        }
    }

    private static async Task FailCorrelatedTaskAsync(HttpClient client, string sessionBaseUrl,
        string correlationId, string reason, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(
            $"{sessionBaseUrl.TrimEnd('/')}/api/tasks/by-correlation/{Uri.EscapeDataString(correlationId)}/fail",
            new AgentTaskFailureRequest(reason), ct);
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }

    private TimeSpan GetShutdownDrainTimeout()
    {
        var configuredSeconds = int.TryParse(config["OpenParrot:RouteWorker:ShutdownDrainTimeoutSeconds"], out var parsedSeconds)
            ? Math.Clamp(parsedSeconds, 1, 300)
            : 30;

        return TimeSpan.FromSeconds(configuredSeconds);
    }

    private async Task TryFinalizeDeadLetteredRunAsync(
        HttpClient sessionClient,
        string sessionBaseUrl,
        AgentRunAttemptFailedException attemptFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await sessionClient.PutAsJsonAsync(
                $"{sessionBaseUrl.TrimEnd('/')}/api/runs/{Uri.EscapeDataString(attemptFailure.RunId)}",
                new RunUpdate(
                    RunStatus.DeadLettered,
                    CompletedAt: DateTimeOffset.UtcNow,
                    FailureReason: attemptFailure.FailureReason),
                cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Failed to finalize dead-lettered run {RunId}.", attemptFailure.RunId);
            throw;
        }
    }

    private async Task TryStoreDeadLetterFailureMessageAsync(
        HttpClient sessionClient,
        string sessionBaseUrl,
        AgentRequest request,
        AgentRunAttemptFailedException? attemptFailure,
        CancellationToken cancellationToken)
    {
        var runReference = attemptFailure is null
            ? string.Empty
            : $" If the problem continues, ask an administrator to review run `{attemptFailure.RunId}`.";
        var content = BuildUserVisibleFailureSummary(attemptFailure?.InnerException)
            + " Please try again."
            + runReference;
        var message = new SessionMessage(
            MessageId: string.Empty,
            UserId: request.UserId,
            Content: content,
            Channel: request.Channel,
            Timestamp: DateTimeOffset.UtcNow,
            RunId: attemptFailure?.RunId,
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.Assistant);

        try
        {
            await StoreDeadLetterFailureMessageAsync(sessionClient, sessionBaseUrl, request.AgentId, message, cancellationToken);
            if (request.Channel == ChannelKind.Schedule)
            {
                await StoreDeadLetterFailureMessageAsync(
                    sessionClient,
                    sessionBaseUrl,
                    request.AgentId,
                    message with { MessageId = string.Empty, Channel = ChannelKind.App },
                    cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Could not store the user-visible failure message for dead-lettered run {RunId}.",
                attemptFailure?.RunId ?? "unknown");
        }
    }

    private static async Task StoreDeadLetterFailureMessageAsync(
        HttpClient sessionClient,
        string sessionBaseUrl,
        string agentId,
        SessionMessage message,
        CancellationToken cancellationToken)
    {
        using var response = await sessionClient.PostAsJsonAsync(
            $"{sessionBaseUrl.TrimEnd('/')}/api/sessions/{Uri.EscapeDataString(agentId)}/messages",
            message,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static string BuildUserVisibleFailureSummary(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not LlmProviderCallException providerFailure)
            {
                continue;
            }

            return providerFailure.FailureKind switch
            {
                LlmProviderFailureKind.Request => "The model provider rejected the request, so the agent could not complete it.",
                LlmProviderFailureKind.Configuration => "The agent could not complete the request because its model provider configuration is invalid.",
                LlmProviderFailureKind.Availability => "The model provider was unavailable, so the agent could not complete the request.",
                _ => "The model provider could not complete the request."
            };
        }

        return "Something went wrong while the agent was processing your request, so it could not be completed.";
    }

    private async Task MarkWorkflowNodeUsageLimitFailedAsync(
        IServiceProvider services,
        AgentRequest request,
        UsageLimitExceededException exception,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.WorkflowPlanId) || string.IsNullOrWhiteSpace(request.WorkflowNodeId))
        {
            return;
        }

        try
        {
            var store = services.GetRequiredService<IDelegationPlanStore>();
            var artifactStore = services.GetRequiredService<IWorkflowArtifactStore>();
            var scheduler = services.GetRequiredService<PlanScheduler>();
            var plan = await store.GetPlanAsync(request.WorkflowPlanId, cancellationToken);
            if (plan is null)
            {
                return;
            }

            var node = (await store.GetNodesAsync(request.WorkflowPlanId, cancellationToken))
                .FirstOrDefault(n => string.Equals(n.NodeId, request.WorkflowNodeId, StringComparison.Ordinal));
            if (node is null)
            {
                return;
            }

            var failedAt = DateTimeOffset.UtcNow;
            var failureReason = UsageLimitExceededException.BuildDetail(exception.Status);
            var currentStatus = ParseNodeStatus(node.Status);
            if (currentStatus is not (DelegationNodeStatus.Queued or DelegationNodeStatus.Blocked))
            {
                return;
            }

            var transitioned = await store.TryTransitionNodeStatusAsync(
                node.Id,
                currentStatus,
                DelegationNodeStatus.Failed,
                entity =>
                {
                    entity.FailureReason = failureReason;
                    entity.CompletedAt = failedAt;
                },
                cancellationToken);

            if (!transitioned)
            {
                return;
            }

            node.FailureReason = failureReason;
            node.CompletedAt = failedAt;
            await artifactStore.RecordNodeResultAsync(
                plan,
                node,
                DelegationNodeStatus.Failed,
                null,
                failureReason,
                failedAt,
                cancellationToken);
            await scheduler.TickAsync(request.WorkflowPlanId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to mark workflow node {PlanId}/{NodeId} as usage-limit blocked.", request.WorkflowPlanId, request.WorkflowNodeId);
        }
    }

    private static DelegationNodeStatus ParseNodeStatus(string raw)
        => Enum.TryParse<DelegationNodeStatus>(raw, ignoreCase: true, out var parsed)
            ? parsed
            : DelegationNodeStatus.Blocked;
}

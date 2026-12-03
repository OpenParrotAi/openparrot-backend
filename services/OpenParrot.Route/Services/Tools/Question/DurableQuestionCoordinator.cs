using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Route-side plumbing for durable <c>user_question</c> resolution. Used by the
/// answer / dismiss / cancel-run endpoints once the in-process registry no
/// longer holds the question (i.e. the asking run already suspended). Talks to
/// Session for the durable row and enqueues the continuation run that resumes
/// the suspended work.
/// </summary>
public sealed class DurableQuestionCoordinator(
    RouteQueue queue,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    IRunEventHub? runEventHub,
    IPendingQuestionRegistry registry,
    ILogger<DurableQuestionCoordinator> logger,
    IServiceScopeFactory? scopeFactory = null,
    IWorkflowArtifactStore? artifactStore = null)
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private string SessionBaseUrl => (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');

    private HttpClient CreateClient() => httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);

    public async Task<PendingQuestionRecord?> GetQuestionAsync(string questionId, CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateClient();
            using var response = await client.GetAsync($"{SessionBaseUrl}/api/questions/{Uri.EscapeDataString(questionId)}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<PendingQuestionRecord>(WebOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Session unreachable: callers treat this as "no durable record" so
            // the in-process fast path keeps working during a Session outage.
            logger.LogWarning(ex, "Durable question lookup failed for {QuestionId}.", questionId);
            return null;
        }
    }

    /// <summary>
    /// Best-effort sync of the durable row for fast-path resolutions (the run is
    /// still blocked in-process). Never throws — the registry resolution must
    /// not be blocked by a Session hiccup.
    /// </summary>
    public async Task TrySyncDurableResolutionAsync(
        string questionId,
        PendingQuestionState state,
        IReadOnlyList<UserQuestionAnswer>? answers,
        CancellationToken cancellationToken)
    {
        try
        {
            await TryResolveAsync(questionId, state, answers, "user", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Durable resolution sync failed for question {QuestionId}.", questionId);
        }
    }

    /// <summary>
    /// Conditionally transitions the durable row out of Pending. Returns false
    /// when a concurrent resolution already won (Session responds 409/404).
    /// </summary>
    public async Task<bool> TryResolveAsync(
        string questionId,
        PendingQuestionState state,
        IReadOnlyList<UserQuestionAnswer>? answers,
        string? resolvedBy,
        CancellationToken cancellationToken)
    {
        var client = CreateClient();
        using var response = await client.PostAsJsonAsync(
            $"{SessionBaseUrl}/api/questions/{Uri.EscapeDataString(questionId)}/resolve",
            new PendingQuestionResolveRequest(state, answers, resolvedBy),
            WebOptions,
            cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            return false;
        }
        response.EnsureSuccessStatusCode();
        return false;
    }

    public async Task PersistUserAnswerMessageAsync(
        PendingQuestionRecord record,
        string status,
        IReadOnlyList<UserQuestionAnswer> answers,
        CancellationToken cancellationToken)
    {
        var message = new SessionMessage(
            MessageId: string.Empty,
            UserId: record.UserId,
            Content: JsonSerializer.Serialize(new { status, answers, questionId = record.QuestionId }, WebOptions),
            Channel: record.Channel,
            Timestamp: DateTimeOffset.UtcNow,
            RunId: record.RunId,
            Role: SessionMessageRole.User,
            Kind: SessionMessageKind.UserAnswer);
        await PostSessionMessageAsync(record, message, cancellationToken);

        // Schedule-channel questions were mirrored into the creator's App chat;
        // mirror the answer too so that chat shows the answered state.
        if (record.Channel == ChannelKind.Schedule && !string.IsNullOrWhiteSpace(record.UserId))
        {
            await PostSessionMessageAsync(record, message with { Channel = ChannelKind.App }, cancellationToken);
        }
    }

    private async Task PostSessionMessageAsync(
        PendingQuestionRecord record,
        SessionMessage message,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateClient();
            var ownerAgentId = record.OwnerAgentId ?? record.AgentId;
            var url = $"{SessionBaseUrl}/api/sessions/{Uri.EscapeDataString(ownerAgentId)}/messages";
            using var response = await client.PostAsJsonAsync(url, message, WebOptions, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "UserAnswer session message write returned {Status} for question {QuestionId}.",
                    (int)response.StatusCode, record.QuestionId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "UserAnswer session message write failed for question {QuestionId}.", record.QuestionId);
        }
    }

    /// <summary>
    /// Enqueues the continuation run that resumes the suspended work. Idempotent
    /// per question and action, so a retried request cannot double-resume.
    /// </summary>
    public async Task<bool> EnqueueContinuationAsync(
        PendingQuestionRecord record,
        string message,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var messageWithContext = await BuildContinuationMessageAsync(record, message, cancellationToken);
        var request = new AgentRequest(
            AgentId: record.AgentId,
            UserId: record.UserId,
            Message: messageWithContext,
            Channel: record.Channel,
            RequestedAt: record.CreatedAt,
            JobId: record.JobId,
            CorrelationId: record.CorrelationId,
            PersistRequestMessageToSession: false,
            LoadConversationHistory: true,
            WorkflowPlanId: record.WorkflowPlanId,
            WorkflowNodeId: record.WorkflowNodeId,
            DelegationOwnerAgentId: record.OwnerAgentId,
            WorkflowArtifactPlanId: record.WorkflowPlanId,
            WorkflowArtifactNodeId: record.WorkflowNodeId, ChatSessionId: record.ChatSessionId, ProjectParentRunId: record.RunId);

        try
        {
            var result = await queue.EnqueueAsync(request, idempotencyKey, cancellationToken);
            if (record.ChatSessionId is not null)
                await new ChatSessionClient(httpClientFactory, config).CompleteSuspendedRunAsync(record.RunId, cancellationToken);
            if (result.IsDuplicate)
            {
                logger.LogInformation(
                    "Continuation for question {QuestionId} was already enqueued (idempotency key {IdempotencyKey}).",
                    record.QuestionId, idempotencyKey);
            }
            return true;
        }
        catch (RouteIdempotencyConflictException)
        {
            logger.LogInformation(
                "Continuation for question {QuestionId} already exists under key {IdempotencyKey} with a different payload; treating as resumed.",
                record.QuestionId, idempotencyKey);
            return true;
        }
    }

    private async Task<string> BuildContinuationMessageAsync(
        PendingQuestionRecord record,
        string continuationMessage,
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null
            || artifactStore is null
            || string.IsNullOrWhiteSpace(record.WorkflowPlanId)
            || string.IsNullOrWhiteSpace(record.WorkflowNodeId))
        {
            return continuationMessage;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            var plan = await store.GetPlanAsync(record.WorkflowPlanId, cancellationToken);
            var nodes = await store.GetNodesAsync(record.WorkflowPlanId, cancellationToken);
            var node = nodes.FirstOrDefault(candidate =>
                string.Equals(candidate.NodeId, record.WorkflowNodeId, StringComparison.Ordinal));
            if (plan is null || node is null)
            {
                return continuationMessage;
            }

            var dependencyIds = DelegationPlanStore.DeserializeDependencies(node.DependsOnJson).ToHashSet(StringComparer.Ordinal);
            var dependencies = nodes.Where(candidate => dependencyIds.Contains(candidate.NodeId)).ToArray();
            var builder = new WorkflowPromptBuilder(artifactStore, logger);
            var originalWork = RoutePromptEnvelope.ReadContent(builder.RenderNodeMessage(node, dependencies, plan.Input));
            var continuation = RoutePromptEnvelope.ReadContent(continuationMessage);
            var kind = RoutePromptEnvelope.TryReadKind(continuationMessage, out var resolvedKind)
                ? resolvedKind
                : RoutePromptKind.QuestionAnswered;
            return RoutePromptEnvelope.Wrap(
                kind,
                $"## Original workflow-node context\n{originalWork}\n\n## Question continuation\n{continuation}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Workflow context reconstruction failed for question {QuestionId}; continuing with the question resolution only.",
                record.QuestionId);
            return continuationMessage;
        }
    }

    /// <summary>
    /// Lists a delegation plan's questions that are still waiting for the user.
    /// Returns an empty list when Session is unreachable (callers are
    /// best-effort cleanup paths).
    /// </summary>
    public async Task<IReadOnlyList<PendingQuestionRecord>> ListPlanQuestionsAsync(string planId, CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateClient();
            using var response = await client.GetAsync(
                $"{SessionBaseUrl}/api/questions?workflowPlanId={Uri.EscapeDataString(planId)}&state={PendingQuestionState.Pending}&limit=200",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Listing pending questions for plan {PlanId} returned {Status}.",
                    planId, (int)response.StatusCode);
                return [];
            }

            var payload = await response.Content.ReadFromJsonAsync<PendingQuestionListResponse>(WebOptions, cancellationToken);
            return payload?.Questions ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Listing pending questions for plan {PlanId} failed.", planId);
            return [];
        }
    }

    /// <summary>
    /// Cancels every question of a plan that is still waiting for the user,
    /// finalizing the suspended runs. Prevents the ghost-resume: without this,
    /// answering a cancelled plan's question would enqueue a continuation and
    /// silently flip the skipped node to Completed.
    /// </summary>
    public async Task<int> CancelPlanQuestionsAsync(string planId, CancellationToken cancellationToken)
    {
        var pending = await ListPlanQuestionsAsync(planId, cancellationToken);
        var cancelled = 0;
        foreach (var record in pending)
        {
            try
            {
                var resolvedDurably = await TryResolveAsync(record.QuestionId, PendingQuestionState.Cancelled, null, "plan-cancel", cancellationToken);

                // Fast path: the asking run is still blocked in-process — the
                // Cancelled resolution makes the tool throw and the orchestrator
                // finalizes the run itself.
                if (registry.Resolve(record.QuestionId, new UserQuestionResolution(UserQuestionStatus.Cancelled, [])))
                {
                    cancelled++;
                    continue;
                }

                if (!resolvedDurably)
                {
                    // A concurrent answer/dismiss won the conditional transition;
                    // that resolution owns the run now — don't cancel underneath it.
                    continue;
                }

                // Durable path: the run already suspended as WaitingForInput.
                await MarkRunCancelledAsync(record, cancellationToken);
                PublishRunEvent(record, "run.cancelled", new
                {
                    runId = record.RunId,
                    questionId = record.QuestionId,
                    status = RunStatus.Failed.ToString(),
                    failureReason = "plan_cancelled"
                });
                await EmitAuditEventAsync(record, "CancelPlanQuestion", "success", $"planId={planId}; questionId={record.QuestionId}", cancellationToken);
                cancelled++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex,
                    "Cancelling question {QuestionId} while cancelling plan {PlanId} failed.",
                    record.QuestionId, planId);
            }
        }

        return cancelled;
    }

    /// <summary>Finalizes a suspended run the user chose to stop.</summary>
    public async Task<bool> MarkRunCancelledAsync(PendingQuestionRecord record, CancellationToken cancellationToken)
    {
        var client = CreateClient();
        using var response = await client.PutAsJsonAsync(
            $"{SessionBaseUrl}/api/runs/{Uri.EscapeDataString(record.RunId)}",
            new RunUpdate(
                Status: RunStatus.Failed,
                CompletedAt: DateTimeOffset.UtcNow,
                FailureReason: "cancelled_by_user"),
            WebOptions,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Cancelling suspended run {RunId} returned {Status} for question {QuestionId}.",
                record.RunId, (int)response.StatusCode, record.QuestionId);
            return false;
        }
        return true;
    }

    public async Task PostRunStepAsync(PendingQuestionRecord record, RunStepType stepType, string status, object payload, CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateClient();
            using var response = await client.PostAsJsonAsync(
                $"{SessionBaseUrl}/api/runs/{Uri.EscapeDataString(record.RunId)}/steps",
                new RunStep(
                    StepId: Guid.NewGuid().ToString("N"),
                    RunId: record.RunId,
                    StepOrder: int.MaxValue,
                    StepType: stepType,
                    Status: status,
                    Name: "user_question",
                    Input: null,
                    Output: JsonSerializer.Serialize(payload, WebOptions),
                    StartedAt: DateTimeOffset.UtcNow,
                    CompletedAt: DateTimeOffset.UtcNow), WebOptions, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug(
                    "Run step {StepType} write returned {Status} for run {RunId}.",
                    stepType, (int)response.StatusCode, record.RunId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Run step {StepType} write failed for run {RunId}.", stepType, record.RunId);
        }
    }

    public void PublishRunEvent(PendingQuestionRecord record, string kind, object payload)
    {
        runEventHub?.Publish(record.RunId, new RunEvent(kind, payload, DateTimeOffset.UtcNow));
    }

    public async Task EmitAuditEventAsync(PendingQuestionRecord record, string action, string status, string details, CancellationToken cancellationToken)
    {
        try
        {
            var client = CreateClient();
            await client.PostAsJsonAsync($"{SessionBaseUrl}/api/audit/events", new AuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                Service: "OpenParrot.Route",
                Scope: "user-question",
                Action: action,
                AgentId: record.AgentId,
                UserId: record.UserId,
                Status: status,
                Details: details,
                Timestamp: DateTimeOffset.UtcNow,
                RunId: record.RunId), WebOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Audit event {Action} failed for question {QuestionId}.", action, record.QuestionId);
        }
    }
}

using OpenParrot.Route.Services.Tools.Question;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Hosts the resolution endpoints for the <c>user_question</c> built-in tool:
/// <list type="bullet">
///   <item><c>POST /api/route/runs/{runId}/questions/{questionId}/answer</c></item>
///   <item><c>POST /api/route/runs/{runId}/questions/{questionId}/dismiss</c> — continue without an answer</item>
///   <item><c>POST /api/route/runs/{runId}/questions/{questionId}/cancel-run</c> — stop the waiting run</item>
///   <item><c>GET  /api/route/questions/{questionId}</c> — durable lookup for Connect fall-through</item>
/// </list>
/// Every resolution has a fast path (the asking run is still blocked in-process
/// during its interactive window; resolving the registry entry unblocks it) and
/// a durable path (the run already suspended as <c>WaitingForInput</c>; the
/// durable row is resolved and, for answer/dismiss, a continuation run is
/// enqueued). Questions never expire — only these explicit resolutions.
/// </summary>
internal sealed class RouteQuestionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/route/runs/{runId}/questions/{questionId}/answer", async (
            HttpContext httpContext,
            string runId,
            string questionId,
            TelegramQuestionAnswerRequest body,
            IConfiguration config,
            IPendingQuestionRegistry registry,
            DurableQuestionCoordinator coordinator,
            ILogger<RouteQuestionEndpointModule> logger,
            CancellationToken cancellationToken) =>
        {
            var authResult = AuthorizeAnswer(httpContext, config);
            if (authResult is not null)
            {
                return authResult;
            }

            // Fast path: the asking run is still blocked in-process.
            if (registry.TryGet(questionId, out var entry) && entry is not null)
            {
                if (!string.Equals(entry.RunId, runId, StringComparison.Ordinal))
                {
                    logger.LogWarning(
                        "Received answer for question {QuestionId} on run {RunId} but it belongs to run {ExpectedRunId}; dropping.",
                        questionId, runId, entry.RunId);
                    return Results.NotFound();
                }

                var resolution = BuildResolution(entry.Questions, body);

                // Keep the durable row (and its notification) in sync; the row is
                // the source of truth for client surfaces even on the fast path.
                await coordinator.TrySyncDurableResolutionAsync(questionId, PendingQuestionState.Answered, resolution.Answers, cancellationToken);

                if (!registry.Resolve(questionId, resolution))
                {
                    // Race: the run suspended between TryGet and Resolve. Fall through
                    // to the durable path below.
                    return await AnswerDurablyAsync(runId, questionId, body, coordinator, logger, cancellationToken);
                }
                return Results.Accepted(value: new { resumed = false, questionId });
            }

            return await AnswerDurablyAsync(runId, questionId, body, coordinator, logger, cancellationToken);
        })
        .WithName("AnswerAgentQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Receive a user's answer to a pending agent question";
            m.Description = "Unblocks the asking run in-place when it is still inside its interactive window; " +
                            "otherwise resolves the durable question and enqueues a continuation run (202 with `resumed: true`).";
            m.Tags = new List<string> { "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeTelegramOutbound);
        });

        routes.MapPost("/api/route/runs/{runId}/questions/{questionId}/dismiss", async (
            HttpContext httpContext,
            string runId,
            string questionId,
            IConfiguration config,
            IPendingQuestionRegistry registry,
            DurableQuestionCoordinator coordinator,
            ILogger<RouteQuestionEndpointModule> logger,
            CancellationToken cancellationToken) =>
        {
            var authResult = AuthorizeAnswer(httpContext, config);
            if (authResult is not null)
            {
                return authResult;
            }

            if (registry.TryGet(questionId, out var entry) && entry is not null)
            {
                if (!string.Equals(entry.RunId, runId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                await coordinator.TrySyncDurableResolutionAsync(questionId, PendingQuestionState.Dismissed, null, cancellationToken);

                if (registry.Resolve(questionId, new UserQuestionResolution(UserQuestionStatus.Dismissed, [])))
                {
                    return Results.Accepted(value: new { resumed = false, questionId });
                }
            }

            return await ResolveSuspendedAsync(
                runId, questionId, PendingQuestionState.Dismissed, coordinator, logger, cancellationToken,
                async record =>
                {
                    await coordinator.PersistUserAnswerMessageAsync(record, "dismissed", [], cancellationToken);
                    await coordinator.EnqueueContinuationAsync(
                        record,
                        UserQuestionContinuationMessageBuilder.BuildDismissed(record),
                        $"uq-dismiss-{questionId}",
                        cancellationToken);
                    await coordinator.PostRunStepAsync(record, RunStepType.RunResumeQueued, "queued", new { questionId, resolution = "dismissed" }, cancellationToken);
                    coordinator.PublishRunEvent(record, "run.resumed", new { runId = record.RunId, questionId, resolution = "dismissed" });
                    await coordinator.EmitAuditEventAsync(record, "DismissQuestion", "success", $"questionId={questionId}; continuation=queued", cancellationToken);
                });
        })
        .WithName("DismissAgentQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Skip a pending agent question (continue without an answer)";
            m.Description = "The agent receives an explicit dismissed result and continues the task without the user's input.";
            m.Tags = new List<string> { "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeTelegramOutbound);
        });

        routes.MapPost("/api/route/runs/{runId}/questions/{questionId}/cancel-run", async (
            HttpContext httpContext,
            string runId,
            string questionId,
            IConfiguration config,
            IPendingQuestionRegistry registry,
            DurableQuestionCoordinator coordinator,
            ILogger<RouteQuestionEndpointModule> logger,
            CancellationToken cancellationToken) =>
        {
            var authResult = AuthorizeAnswer(httpContext, config);
            if (authResult is not null)
            {
                return authResult;
            }

            if (registry.TryGet(questionId, out var entry) && entry is not null)
            {
                if (!string.Equals(entry.RunId, runId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                await coordinator.TrySyncDurableResolutionAsync(questionId, PendingQuestionState.Cancelled, null, cancellationToken);

                // The blocked tool throws RunCancelledByUserException; the
                // orchestrator finalizes the run as Failed(cancelled_by_user).
                if (registry.Resolve(questionId, new UserQuestionResolution(UserQuestionStatus.Cancelled, [])))
                {
                    return Results.Accepted(value: new { cancelled = true, questionId });
                }
            }

            return await ResolveSuspendedAsync(
                runId, questionId, PendingQuestionState.Cancelled, coordinator, logger, cancellationToken,
                async record =>
                {
                    await coordinator.MarkRunCancelledAsync(record, cancellationToken);
                    coordinator.PublishRunEvent(record, "run.cancelled", new
                    {
                        runId = record.RunId,
                        questionId,
                        status = RunStatus.Failed.ToString(),
                        failureReason = "cancelled_by_user"
                    });
                    await coordinator.EmitAuditEventAsync(record, "CancelRun", "success", $"questionId={questionId}; run cancelled by user", cancellationToken);
                });
        })
        .WithName("CancelRunForAgentQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Stop the run that is waiting on a pending agent question";
            m.Description = "Finalizes the waiting run as Failed(cancelled_by_user) instead of answering the question.";
            m.Tags = new List<string> { "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteWrite);
        });

        routes.MapGet("/api/route/questions/{questionId}", async (
            HttpContext httpContext,
            string questionId,
            IConfiguration config,
            DurableQuestionCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var record = await coordinator.GetQuestionAsync(questionId, cancellationToken);
            return record is null ? Results.NotFound() : Results.Ok(record);
        })
        .WithName("GetAgentQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Fetch the durable record of an agent question";
            m.Description = "Used by Connect to validate answers after its in-memory caches expired.";
            m.Tags = new List<string> { "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteRead);
        });
    }

    private static async Task<IResult> AnswerDurablyAsync(
        string runId,
        string questionId,
        TelegramQuestionAnswerRequest body,
        DurableQuestionCoordinator coordinator,
        ILogger<RouteQuestionEndpointModule> logger,
        CancellationToken cancellationToken)
    {
        var record = await coordinator.GetQuestionAsync(questionId, cancellationToken);
        if (record is null || !string.Equals(record.RunId, runId, StringComparison.Ordinal))
        {
            logger.LogDebug(
                "Received answer for unknown user_question {QuestionId} on run {RunId}; dropping.",
                questionId, runId);
            return Results.NotFound();
        }
        if (record.State != PendingQuestionState.Pending)
        {
            return Results.NotFound(new { error = "question_no_longer_pending", state = record.State.ToString() });
        }

        var resolution = BuildResolution(record.Questions, body);
        if (!await coordinator.TryResolveAsync(questionId, PendingQuestionState.Answered, resolution.Answers, "user", cancellationToken))
        {
            // A concurrent answer/dismiss/cancel won the conditional transition.
            return Results.NotFound(new { error = "question_no_longer_pending" });
        }

        await coordinator.PersistUserAnswerMessageAsync(record, "answered", resolution.Answers, cancellationToken);
        await coordinator.EnqueueContinuationAsync(
            record,
            UserQuestionContinuationMessageBuilder.BuildAnswered(record, resolution.Answers),
            $"uq-resume-{questionId}",
            cancellationToken);
        await coordinator.PostRunStepAsync(record, RunStepType.RunResumeQueued, "queued", new { questionId, resolution = "answered" }, cancellationToken);
        coordinator.PublishRunEvent(record, "run.resumed", new { runId = record.RunId, questionId, resolution = "answered" });
        await coordinator.EmitAuditEventAsync(record, "AnswerQuestion", "success", $"questionId={questionId}; continuation=queued", cancellationToken);

        return Results.Accepted(value: new { resumed = true, questionId });
    }

    private static async Task<IResult> ResolveSuspendedAsync(
        string runId,
        string questionId,
        PendingQuestionState targetState,
        DurableQuestionCoordinator coordinator,
        ILogger<RouteQuestionEndpointModule> logger,
        CancellationToken cancellationToken,
        Func<PendingQuestionRecord, Task> onResolved)
    {
        var record = await coordinator.GetQuestionAsync(questionId, cancellationToken);
        if (record is null || !string.Equals(record.RunId, runId, StringComparison.Ordinal))
        {
            logger.LogDebug(
                "Received {TargetState} for unknown user_question {QuestionId} on run {RunId}; dropping.",
                targetState, questionId, runId);
            return Results.NotFound();
        }
        if (record.State != PendingQuestionState.Pending)
        {
            return Results.NotFound(new { error = "question_no_longer_pending", state = record.State.ToString() });
        }

        if (!await coordinator.TryResolveAsync(questionId, targetState, null, "user", cancellationToken))
        {
            return Results.NotFound(new { error = "question_no_longer_pending" });
        }

        await onResolved(record);
        return Results.Accepted(value: new { resumed = targetState == PendingQuestionState.Dismissed, questionId });
    }

    private static IResult? AuthorizeAnswer(HttpContext httpContext, IConfiguration config)
    {
        var routeResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteWrite);
        if (routeResult is null)
        {
            return null;
        }

        var telegramResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeTelegramOutbound);
        if (telegramResult is null)
        {
            return null;
        }

        return routeResult;
    }

    internal static UserQuestionResolution BuildResolution(IReadOnlyList<QuestionDescriptor> questions, TelegramQuestionAnswerRequest body)
    {
        if (questions.Count == 0)
        {
            return new UserQuestionResolution(UserQuestionStatus.Answered, []);
        }

        var answers = new List<UserQuestionAnswer>(questions.Count);
        for (var i = 0; i < questions.Count; i++)
        {
            var question = questions[i];
            var structured = body.Answers?
                .FirstOrDefault(x => x.QuestionIndex == i);
            switch (question.Type)
            {
                case "open":
                    {
                        answers.Add(new UserQuestionAnswer(question.Header, [], structured?.CustomText ?? body.CustomText));
                        break;
                    }
                case "single":
                    {
                        var label = structured?.SelectedLabels?.FirstOrDefault()
                            ?? (body.SelectedLabels is { Count: > 0 } labels ? labels[Math.Min(i, labels.Count - 1)] : null);
                        var resolvedLabel = ResolveOptionLabel(question, label);
                        answers.Add(new UserQuestionAnswer(question.Header, resolvedLabel is null ? [] : [resolvedLabel], structured?.CustomText ?? body.CustomText));
                        break;
                    }
                case "multiple":
                    {
                        var labels = structured?.SelectedLabels;
                        if (labels is null && body.SelectedLabels is { Count: > 0 } legacyLabels)
                        {
                            var legacyLabel = legacyLabels[Math.Min(i, legacyLabels.Count - 1)];
                            labels = legacyLabel.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        }

                        var resolvedLabels = ResolveOptionLabels(question, labels);
                        answers.Add(new UserQuestionAnswer(question.Header, resolvedLabels, structured?.CustomText ?? body.CustomText));
                        break;
                    }
                default:
                    {
                        answers.Add(new UserQuestionAnswer(question.Header, [], null));
                        break;
                    }
            }
        }
        return new UserQuestionResolution(UserQuestionStatus.Answered, answers);
    }

    private static string? ResolveOptionLabel(QuestionDescriptor question, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || question.Options is null)
        {
            return null;
        }
        foreach (var option in question.Options)
        {
            if (string.Equals(option.Label, candidate, StringComparison.Ordinal))
            {
                return option.Label;
            }
        }
        return null;
    }

    private static IReadOnlyList<string> ResolveOptionLabels(QuestionDescriptor question, IEnumerable<string>? candidates)
    {
        if (candidates is null || question.Options is null)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var candidate in candidates)
        {
            var resolved = ResolveOptionLabel(question, candidate);
            if (resolved is not null && !result.Contains(resolved, StringComparer.Ordinal))
            {
                result.Add(resolved);
            }
        }
        return result;
    }
}

using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Client-facing resolution endpoints for the <c>user_question</c> built-in tool.
/// Authenticated Tauri app clients (JWT or client API key carrying
/// the <c>questions:write</c> scope; <c>messages:write</c> / <c>agents:read</c>
/// accepted for older clients) resolve a pending question here:
/// <list type="bullet">
///   <item><c>POST /api/channels/{channelKind}/questions/{questionId}/answer</c></item>
///   <item><c>POST /api/channels/{channelKind}/questions/{questionId}/dismiss</c> — continue without an answer</item>
///   <item><c>POST /api/channels/{channelKind}/questions/{questionId}/cancel-run</c> — stop the waiting run</item>
/// </list>
/// Validation first consults the in-memory question cache; on a miss it falls
/// through to Route's durable lookup, so questions stay answerable indefinitely
/// (the cache TTL is an optimization, not a deadline). Ownership is enforced
/// against the durable record's user id.
///
/// Telegram uses its own direct path (<see cref="TelegramPollingService"/>
/// + <see cref="TelegramAnswerPoster"/>) and does not flow through these
/// endpoints. Schedule is unsupported (no listener).
/// </summary>
internal sealed class ChannelQuestionAnswerEndpointModule : IEndpointModule
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/channels/{channelKind}/questions/{questionId}/answer", async (
            HttpContext httpContext,
            string channelKind,
            string questionId,
            ChannelQuestionAnswerRequest body,
            IConfiguration config,
            IConnectQuestionContextCache cache,
            IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers["X-OpenParrot-Question-Answer-Auth"] = "v3";
            var validation = await ValidateAsync(httpContext, channelKind, questionId, body?.RunId, config, cache, httpClientFactory, cancellationToken);
            if (validation.Error is not null)
            {
                return validation.Error;
            }
            if (body is null)
            {
                return Results.BadRequest("Request body is required.");
            }

            var pending = validation.Pending!;
            var answerBody = new TelegramQuestionAnswerRequest(
                SelectedLabels: body.SelectedLabels,
                CustomText: body.CustomText,
                Answers: body.Answers);
            return await ForwardToRouteAsync(
                httpClientFactory, config, cache, pending,
                $"questions/{Uri.EscapeDataString(pending.QuestionId)}/answer",
                answerBody, cancellationToken);
        })
        .WithName("AnswerChannelQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Answer a pending user_question for a non-Telegram channel";
            m.Tags = new List<string> { "channel", "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeQuestionsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeMessagesWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPost("/api/channels/{channelKind}/questions/{questionId}/dismiss", async (
            HttpContext httpContext,
            string channelKind,
            string questionId,
            ChannelQuestionControlRequest body,
            IConfiguration config,
            IConnectQuestionContextCache cache,
            IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
        {
            var validation = await ValidateAsync(httpContext, channelKind, questionId, body?.RunId, config, cache, httpClientFactory, cancellationToken);
            if (validation.Error is not null)
            {
                return validation.Error;
            }

            var pending = validation.Pending!;
            return await ForwardToRouteAsync(
                httpClientFactory, config, cache, pending,
                $"questions/{Uri.EscapeDataString(pending.QuestionId)}/dismiss",
                new { }, cancellationToken);
        })
        .WithName("DismissChannelQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Skip a pending user_question (the agent continues without an answer)";
            m.Tags = new List<string> { "channel", "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeQuestionsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeMessagesWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPost("/api/channels/{channelKind}/questions/{questionId}/cancel-run", async (
            HttpContext httpContext,
            string channelKind,
            string questionId,
            ChannelQuestionControlRequest body,
            IConfiguration config,
            IConnectQuestionContextCache cache,
            IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
        {
            var validation = await ValidateAsync(httpContext, channelKind, questionId, body?.RunId, config, cache, httpClientFactory, cancellationToken);
            if (validation.Error is not null)
            {
                return validation.Error;
            }

            var pending = validation.Pending!;
            return await ForwardToRouteAsync(
                httpClientFactory, config, cache, pending,
                $"questions/{Uri.EscapeDataString(pending.QuestionId)}/cancel-run",
                new { }, cancellationToken);
        })
        .WithName("CancelRunForChannelQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Stop the run that is waiting on a pending user_question";
            m.Tags = new List<string> { "channel", "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeQuestionsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeMessagesWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }

    private sealed record ValidationResult(PendingChannelQuestion? Pending, IResult? Error);

    private static async Task<ValidationResult> ValidateAsync(
        HttpContext httpContext,
        string channelKind,
        string questionId,
        string? runId,
        IConfiguration config,
        IConnectQuestionContextCache cache,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        var authResult = AuthorizeAnswer(httpContext, config);
        if (authResult is not null)
        {
            return new ValidationResult(null, authResult);
        }

        if (!Enum.TryParse<ChannelKind>(channelKind, ignoreCase: true, out var parsedChannel))
        {
            return new ValidationResult(null, Results.BadRequest($"Unsupported channelKind '{channelKind}'."));
        }
        if (parsedChannel is ChannelKind.Telegram or ChannelKind.Schedule or ChannelKind.Email)
        {
            return new ValidationResult(null, Results.BadRequest($"user_question resolutions are not supported through this endpoint for channel '{parsedChannel}'."));
        }
        if (string.IsNullOrWhiteSpace(questionId))
        {
            return new ValidationResult(null, Results.BadRequest("questionId is required."));
        }
        if (string.IsNullOrWhiteSpace(runId))
        {
            return new ValidationResult(null, Results.BadRequest("runId is required."));
        }

        var pending = cache.Get(questionId)
            ?? await RehydrateFromRouteAsync(questionId, config, cache, httpClientFactory, cancellationToken);
        if (pending is null)
        {
            return new ValidationResult(null, Results.NotFound(new { error = "unknown_question", message = "No pending question matches this questionId for the current client." }));
        }

        var authenticatedPrincipal = OpenParrotPrincipal.From(httpContext);
        if (authenticatedPrincipal?.Kind == OpenParrotPrincipalKind.Client
            && string.IsNullOrWhiteSpace(pending.UserId))
        {
            // Legacy cache entries may predate owner capture. A Client principal is
            // bound to one configured user, so it must never act on an ownerless
            // cached record. Refresh from Route's durable record and fail closed
            // when Route cannot prove a non-empty owner.
            var durablePending = await RehydrateFromRouteAsync(
                questionId, config, cache, httpClientFactory, cancellationToken);
            if (durablePending is null || string.IsNullOrWhiteSpace(durablePending.UserId))
            {
                return new ValidationResult(null, Results.Json(
                    new { error = "question_owner_unverified", message = "Question ownership could not be verified." },
                    statusCode: StatusCodes.Status403Forbidden));
            }

            pending = durablePending;
        }

        if (!string.Equals(pending.RunId, runId, StringComparison.Ordinal))
        {
            return new ValidationResult(null, Results.Conflict(new { error = "run_id_mismatch", message = "The runId in the body does not match the pending question." }));
        }
        // The App is the interactive surface for Schedule questions and for
        // Web-channel task runs dispatched from the desktop task board. A Web
        // chat question must still be answered through its original channel.
        var appControlSurface = parsedChannel == ChannelKind.App
            && pending.Channel == ChannelKind.Schedule;
        if (parsedChannel == ChannelKind.App && pending.Channel == ChannelKind.Web)
        {
            var durable = await GetPendingQuestionFromRouteAsync(
                questionId, config, httpClientFactory, cancellationToken);
            appControlSurface = durable is not null
                && durable.Channel == ChannelKind.Web
                && string.Equals(durable.RunId, pending.RunId, StringComparison.Ordinal)
                && AgentTaskCorrelation.TryParse(durable.CorrelationId, out _);
            if (appControlSurface)
            {
                // Use the durable owner for the authorization check below even
                // when a legacy cache entry did not include a user id.
                pending = pending with { UserId = durable!.UserId };
            }
        }
        if (pending.Channel != parsedChannel && !appControlSurface)
        {
            return new ValidationResult(null, Results.Conflict(new { error = "channel_mismatch", message = $"The pending question is for channel '{pending.Channel}', not '{parsedChannel}'." }));
        }

        if (authenticatedPrincipal?.Kind == OpenParrotPrincipalKind.Client
            && !OpenParrotSecurity.ClientCanAccessAgent(authenticatedPrincipal, pending.AgentId))
        {
            return new ValidationResult(null, Results.StatusCode(StatusCodes.Status403Forbidden));
        }

        // Ownership: the durable record knows which user the agent asked. Client
        // principals with legacy ownerless cache entries were rehydrated above;
        // other authenticated principals are checked whenever both ids are known.
        var effectiveUserId = PrincipalHelpers.ResolveEffectiveTaskUserId(authenticatedPrincipal, null);
        var ownerMismatch = authenticatedPrincipal?.Kind == OpenParrotPrincipalKind.Client
            ? string.IsNullOrWhiteSpace(pending.UserId)
                || string.IsNullOrWhiteSpace(effectiveUserId)
                || !string.Equals(pending.UserId, effectiveUserId, StringComparison.Ordinal)
            : !string.IsNullOrWhiteSpace(pending.UserId)
                && !string.IsNullOrWhiteSpace(effectiveUserId)
                && !string.Equals(pending.UserId, effectiveUserId, StringComparison.Ordinal);
        if (ownerMismatch)
        {
            return new ValidationResult(null, Results.Json(
                new { error = "question_owner_mismatch", message = "This question was asked to a different user." },
                statusCode: StatusCodes.Status403Forbidden));
        }

        if (parsedChannel == ChannelKind.App && !string.IsNullOrWhiteSpace(effectiveUserId))
        {
            try
            {
                var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
                var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
                var compressionResponse = await client.GetAsync(
                    $"{sessionBaseUrl}/api/sessions/{Uri.EscapeDataString(pending.AgentId)}/history-compressions/current?userId={Uri.EscapeDataString(effectiveUserId)}&channel=App",
                    cancellationToken);
                if (compressionResponse.IsSuccessStatusCode)
                {
                    if (await ForwardingHelpers.IsActiveHistoryCompressionResponseAsync(compressionResponse, cancellationToken))
                    {
                        return new ValidationResult(null, Results.Problem(
                            title: "Chat history compression in progress",
                            detail: "Wait for chat-history compression to finish before changing this question.",
                            statusCode: StatusCodes.Status409Conflict,
                            extensions: new Dictionary<string, object?> { ["code"] = "chat_history_compression_in_progress" }));
                    }
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Session availability is already enforced by the downstream durable question mutation.
            }
        }

        return new ValidationResult(pending, null);
    }

    /// <summary>
    /// Cache-miss fall-through: questions are durable and never expire, so ask
    /// Route for the persisted record and re-prime the cache. This is what keeps
    /// a question answerable hours or days after Connect's caches rolled over.
    /// </summary>
    private static async Task<PendingChannelQuestion?> RehydrateFromRouteAsync(
        string questionId,
        IConfiguration config,
        IConnectQuestionContextCache cache,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        var record = await GetPendingQuestionFromRouteAsync(
            questionId, config, httpClientFactory, cancellationToken);
        if (record is null)
        {
            return null;
        }

        var pending = new PendingChannelQuestion(
            QuestionId: record.QuestionId,
            RunId: record.RunId,
            AgentId: record.OwnerAgentId ?? record.AgentId,
            UserId: record.UserId,
            Channel: record.Channel,
            Headers: record.Questions.Select(q => q.Header).ToArray(),
            ExpiresAt: DateTimeOffset.UtcNow.Add(ConnectQuestionContextCache.ResolveTtl(config)));
        cache.Put(pending);
        return pending;
    }

    private static async Task<PendingQuestionRecord?> GetPendingQuestionFromRouteAsync(
        string questionId,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        var routeBaseUrl = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        try
        {
            using var response = await client.GetAsync(
                $"{routeBaseUrl}/api/route/questions/{Uri.EscapeDataString(questionId)}",
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var record = await response.Content.ReadFromJsonAsync<PendingQuestionRecord>(WebOptions, cancellationToken);
            return record?.State == PendingQuestionState.Pending ? record : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<IResult> ForwardToRouteAsync<TBody>(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        IConnectQuestionContextCache cache,
        PendingChannelQuestion pending,
        string action,
        TBody body,
        CancellationToken cancellationToken)
    {
        var routeBaseUrl = config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";
        var url = $"{routeBaseUrl.TrimEnd('/')}/api/route/runs/{Uri.EscapeDataString(pending.RunId)}/{action}";
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);

        using var response = await client.PostAsJsonAsync(url, body, WebOptions, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            cache.Remove(pending.QuestionId);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(payload)
                ? Results.Accepted()
                : Results.Content(payload, "application/json", statusCode: StatusCodes.Status202Accepted);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Route says the question is no longer pending (already resolved or the
            // run is gone). Drop the local cache entry so future calls don't see it.
            cache.Remove(pending.QuestionId);
            return Results.NotFound(new { error = "question_no_longer_pending" });
        }
        return Results.Problem(
            statusCode: StatusCodes.Status502BadGateway,
            title: "Route question endpoint failed",
            detail: $"status={(int)response.StatusCode}");
    }

    private static IResult? AuthorizeAnswer(HttpContext httpContext, IConfiguration config)
    {
        var questionsResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeQuestionsWrite);
        if (questionsResult is null)
        {
            return null;
        }

        var messagesResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeMessagesWrite);
        if (messagesResult is null)
        {
            return null;
        }

        var agentsResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
        if (agentsResult is null)
        {
            return null;
        }

        return Results.Json(
            new
            {
                error = "missing_answer_scope",
                message = "Authenticated caller cannot answer this question because none of questions:write, messages:write, or agents:read is available.",
                acceptedScopes = new[]
                {
                    OpenParrotSecurity.ScopeQuestionsWrite,
                    OpenParrotSecurity.ScopeMessagesWrite,
                    OpenParrotSecurity.ScopeAgentsRead
                },
                auth = DescribeAuth(httpContext)
            },
            statusCode: StatusCodes.Status403Forbidden);
    }

    private static object DescribeAuth(HttpContext httpContext)
    {
        return new
        {
            hasApiKey = httpContext.Request.Headers.ContainsKey(OpenParrotSecurity.ApiKeyHeader),
            hasBearer = httpContext.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        };
    }
}

/// <summary>
/// Client-facing request body for the channel answer endpoint. Carries the
/// <c>runId</c> as a required trust-anchor field and the answer itself.
/// </summary>
public sealed record ChannelQuestionAnswerRequest(
    string RunId,
    IReadOnlyList<string>? SelectedLabels,
    string? CustomText,
    IReadOnlyList<QuestionAnswerSubmission>? Answers = null);

/// <summary>
/// Client-facing request body for dismiss / cancel-run. The <c>runId</c> is the
/// trust anchor that must match the pending question.
/// </summary>
public sealed record ChannelQuestionControlRequest(string RunId);

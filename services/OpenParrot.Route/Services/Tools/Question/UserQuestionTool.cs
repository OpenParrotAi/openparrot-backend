using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Built-in tool that pauses a run until the user answers one or more structured
/// questions. Behavior summary:
/// <list type="bullet">
///   <item>Schedule channel: returns <c>status="unsupported_channel"</c> immediately,
///     no event, no pending entry.</item>
///   <item>Telegram channel: POSTs the question to Connect with an inline keyboard,
///     publishes <c>agent.question</c> + <c>agent.question.notification</c> on the
///     run hub, and blocks on a <see cref="TaskCompletionSource{TResult}"/>.</item>
///   <item>App / Web: same events, no Telegram-specific dispatch (clients subscribe
///     to the event).</item>
/// </list>
/// The question is persisted durably (Session PendingQuestions + a
/// <c>user_question</c> notification) before the tool blocks. The in-process
/// wait only covers the short interactive window: if the user answers within
/// it the run continues in-place; otherwise the tool throws
/// <see cref="RunSuspendedForUserInputException"/> so the orchestrator parks
/// the run as <c>WaitingForInput</c> and frees the worker. The question itself
/// never expires — it is resolved only by an explicit answer, skip, or stop.
/// </summary>
public sealed class UserQuestionTool(
    IPendingQuestionRegistry registry,
    IQuestionEventPublisher eventPublisher,
    IChannelQuestionDispatcher channelQuestionDispatcher,
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    ILogger<UserQuestionTool> logger) : IBuiltinTool
{
    private const int MaxHeaderLength = 32;
    private const int MaxQuestionLength = 1024;
    private const int MaxOptionLabelLength = 128;

    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string Name => "user_question";

    private static string ResolveAskingAgentDisplayName(ToolContext context)
        => string.IsNullOrWhiteSpace(context.AgentConfig.DisplayName)
            ? context.AgentId
            : context.AgentConfig.DisplayName.Trim();

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var limits = ResolveLimits();

        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.ArgumentsJson) ? "{}" : context.ArgumentsJson);
        if (!document.RootElement.TryGetProperty("questions", out var questionsArray) || questionsArray.ValueKind != JsonValueKind.Array)
        {
            throw InvalidQuestion("questions_required", "user_question requires a 'questions' array.", "questions");
        }
        if (questionsArray.GetArrayLength() < 1)
        {
            throw InvalidQuestion("questions_empty", "user_question requires at least one question.", "questions");
        }
        if (questionsArray.GetArrayLength() > limits.MaxQuestionsPerCall)
        {
            throw InvalidQuestion("too_many_questions", $"user_question supports at most {limits.MaxQuestionsPerCall} questions per call.", "questions");
        }

        var questions = ParseQuestions(questionsArray, limits.MaxOptionsPerQuestion);

        if (context.Channel == ChannelKind.Schedule)
        {
            if (ResolveEnableScheduleQuestions())
            {
                return await SuspendScheduleQuestionAsync(context, questions, cancellationToken);
            }

            // Legacy soft-no-op: with the feature flag off, Schedule runs cannot
            // ask the user and continue without an answer.
            return JsonSerializer.Serialize(new UserQuestionResult(
                Status: "unsupported_channel",
                Answers: []), WebOptions);
        }

        var pendingForRun = CountPendingForRun(context.RunId);
        if (pendingForRun >= limits.MaxPendingPerRun)
        {
            throw new ToolUsageException(
                "question_already_pending",
                ToolExecutionFailureKind.Conflict,
                "A user question is already pending for this run.",
                recoveryHint: "Continue without another question or wait for the existing question to be resolved.");
        }

        var now = DateTimeOffset.UtcNow;
        var questionId = Guid.NewGuid().ToString("N");
        var userId = context.UserId ?? string.Empty;
        var ownerAgentId = context.DelegationOwnerAgentId ?? context.AgentId;
        var askingAgentDisplayName = ResolveAskingAgentDisplayName(context);

        var entry = new PendingQuestionEntry
        {
            QuestionId = questionId,
            RunId = context.RunId,
            ToolCallId = context.ToolCallId,
            AgentId = context.AgentId,
            OwnerAgentId = ownerAgentId,
            AskingAgentDisplayName = askingAgentDisplayName,
            UserId = userId,
            Channel = context.Channel,
            Questions = questions,
            CreatedAt = now
        };
        registry.Register(entry);

        // Persist the durable question row (plus its user_question notification)
        // BEFORE blocking, so the question survives crashes and restarts from the
        // moment it exists. If Session is unreachable the call degrades to the
        // legacy in-window timeout for this one question — never an un-durable
        // suspension.
        var durable = await TryCreateDurableQuestionAsync(context, questionId, userId, questions, cancellationToken);

        // Publish events.
        eventPublisher.PublishQuestion(new AgentQuestionPayload(
            context.RunId, context.AgentId, userId, context.Channel,
            questionId, context.ToolCallId, questions, ownerAgentId, askingAgentDisplayName));
        eventPublisher.PublishNotification(new AgentQuestionNotificationPayload(
            context.RunId, context.AgentId, userId, context.Channel,
            questionId,
            questions.Select(q => q.Header).ToArray(),
            questions[0].Question,
            now,
            ownerAgentId,
            askingAgentDisplayName));

        // Best-effort session persistence of the question prompt.
        _ = PersistSessionMessageAsync(
            context,
            new SessionMessage(
                MessageId: string.Empty,
                UserId: userId,
                Content: JsonSerializer.Serialize(new
                {
                    questionId,
                    runId = context.RunId,
                    questions,
                    askingAgentId = context.AgentId,
                    askingAgentDisplayName,
                    ownerAgentId
                }, WebOptions),
                Channel: context.Channel,
                Timestamp: now,
                RunId: context.RunId,
                Role: SessionMessageRole.Assistant,
                Kind: SessionMessageKind.AgentQuestion),
            cancellationToken);

        // Best-effort channel dispatch. The dispatcher stores the question in
        // Connect's ConnectQuestionContextCache for any non-Schedule channel so the
        // client-facing answer endpoint can resolve the question later. Telegram
        // also gets a real sendMessage with inline keyboard.
        if (context.Channel != ChannelKind.Schedule)
        {
            long chatId = 0;
            if (context.Channel == ChannelKind.Telegram)
            {
                var resolved = channelQuestionDispatcher.ResolveTelegramChatIdForUser(ownerAgentId, userId);
                if (resolved is not null)
                {
                    chatId = resolved.Value;
                }
                else
                {
                    logger.LogWarning(
                        "user_question {QuestionId} for agent {AgentId} could not resolve a Telegram chat for user {UserId}; the user will not see the question.",
                        questionId, ownerAgentId, userId);
                }
            }
            _ = channelQuestionDispatcher.DispatchAsync(context.Channel, context.RunId, ownerAgentId, userId, chatId, questions, questionId, cancellationToken);
        }

        // Block for the interactive window only: an answer within it returns in
        // this run; window elapse (or shutdown) suspends the run durably. The
        // question itself has no deadline.
        using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        windowCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, limits.InteractiveWaitMs)));

        try
        {
            var resolution = await entry.Completion.Task.WaitAsync(windowCts.Token);
            if (resolution.Status == UserQuestionStatus.Cancelled)
            {
                throw new RunCancelledByUserException(questionId);
            }

            if (resolution.Status == UserQuestionStatus.Answered)
            {
                _ = PersistSessionMessageAsync(
                    context,
                    new SessionMessage(
                        MessageId: string.Empty,
                        UserId: userId,
                        Content: JsonSerializer.Serialize(new
                        {
                            status = "answered",
                            answers = resolution.Answers
                        }, WebOptions),
                        Channel: context.Channel,
                        Timestamp: DateTimeOffset.UtcNow,
                        RunId: context.RunId,
                        Role: SessionMessageRole.User,
                        Kind: SessionMessageKind.UserAnswer),
                    cancellationToken);
            }
            return Serialize(resolution);
        }
        catch (OperationCanceledException) when (durable)
        {
            // Interactive window elapsed or the worker is shutting down while the
            // durable row exists: suspend instead of expiring the question.
            registry.Discard(questionId);
            await TryMarkDurableQuestionSuspendedAsync(context, questionId);
            throw new RunSuspendedForUserInputException(questionId, context.ToolCallId, Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Legacy fallback (durable persistence failed): worker shutdown.
            registry.Discard(questionId);
            return Serialize(new UserQuestionResolution(UserQuestionStatus.Dismissed, []));
        }
        catch (OperationCanceledException)
        {
            // Legacy fallback (durable persistence failed): window elapsed.
            registry.Discard(questionId);
            return Serialize(new UserQuestionResolution(UserQuestionStatus.Timeout, []));
        }
        finally
        {
            // Make sure the entry is gone; Resolve already removed it on success.
            registry.Discard(questionId);
        }
    }

    /// <summary>
    /// Schedule-channel questions (feature-flagged): nobody is watching a
    /// scheduled run, so there is no interactive window — the question is
    /// persisted durably, mirrored into the creator's App chat, and the run
    /// suspends immediately as WaitingForInput. The user answers later from the
    /// app; the continuation run keeps the Schedule channel so the final result
    /// still flows through the job's normal outbound delivery.
    /// </summary>
    private async Task<string> SuspendScheduleQuestionAsync(
        ToolContext context,
        IReadOnlyList<QuestionDescriptor> questions,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var questionId = Guid.NewGuid().ToString("N");
        var userId = context.UserId ?? string.Empty;
        var ownerAgentId = context.DelegationOwnerAgentId ?? context.AgentId;
        var askingAgentDisplayName = ResolveAskingAgentDisplayName(context);

        var durable = await TryCreateDurableQuestionAsync(context, questionId, userId, questions, cancellationToken);
        if (!durable)
        {
            // Never suspend un-durably: fall back to the legacy soft no-op so
            // the scheduled run continues without an answer.
            logger.LogWarning(
                "user_question {QuestionId} on the Schedule channel could not be persisted durably; returning unsupported_channel.",
                questionId);
            return JsonSerializer.Serialize(new UserQuestionResult(
                Status: "unsupported_channel",
                Answers: []), WebOptions);
        }

        eventPublisher.PublishQuestion(new AgentQuestionPayload(
            context.RunId, context.AgentId, userId, context.Channel,
            questionId, context.ToolCallId, questions, ownerAgentId, askingAgentDisplayName));
        eventPublisher.PublishNotification(new AgentQuestionNotificationPayload(
            context.RunId, context.AgentId, userId, context.Channel,
            questionId,
            questions.Select(q => q.Header).ToArray(),
            questions[0].Question,
            now,
            ownerAgentId,
            askingAgentDisplayName));

        // Persist the question prompt on the Schedule channel AND as an App
        // mirror: only initial/final messages are mirrored by the orchestrator,
        // and the question must show up in the creator's App chat to be
        // answerable there. Awaited — the run suspends right after, so these
        // writes must not race the finalization.
        var questionMessage = new SessionMessage(
            MessageId: string.Empty,
            UserId: userId,
            Content: JsonSerializer.Serialize(new
            {
                questionId,
                runId = context.RunId,
                questions,
                askingAgentId = context.AgentId,
                askingAgentDisplayName,
                ownerAgentId
            }, WebOptions),
            Channel: context.Channel,
            Timestamp: now,
            RunId: context.RunId,
            Role: SessionMessageRole.Assistant,
            Kind: SessionMessageKind.AgentQuestion);
        await PersistSessionMessageAsync(context, questionMessage, cancellationToken);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            await PersistSessionMessageAsync(
                context,
                questionMessage with { Channel = ChannelKind.App },
                cancellationToken);
        }

        await TryMarkDurableQuestionSuspendedAsync(context, questionId);
        throw new RunSuspendedForUserInputException(questionId, context.ToolCallId, Name);
    }

    private bool ResolveEnableScheduleQuestions()
    {
        return bool.TryParse(config["OpenParrot:UserQuestion:EnableScheduleQuestions"], out var enabled) && enabled;
    }

    private async Task<bool> TryCreateDurableQuestionAsync(
        ToolContext context,
        string questionId,
        string userId,
        IReadOnlyList<QuestionDescriptor> questions,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var url = $"{context.SessionBaseUrl.TrimEnd('/')}/api/questions";
            using var response = await client.PostAsJsonAsync(url, new PendingQuestionCreate(
                QuestionId: questionId,
                RunId: context.RunId,
                ToolCallId: context.ToolCallId,
                AgentId: context.AgentId,
                UserId: userId,
                Channel: context.Channel,
                Questions: questions,
                CorrelationId: context.CorrelationId,
                WorkflowPlanId: context.WorkflowPlanId,
                WorkflowNodeId: context.WorkflowNodeId,
                JobId: context.JobId,
                OwnerAgentId: context.DelegationOwnerAgentId ?? context.AgentId,
                AskingAgentDisplayName: ResolveAskingAgentDisplayName(context)), WebOptions, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            logger.LogWarning(
                "user_question {QuestionId} durable persistence returned {Status} for run {RunId}; falling back to the in-window timeout for this question.",
                questionId, (int)response.StatusCode, context.RunId);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "user_question {QuestionId} durable persistence failed for run {RunId}; falling back to the in-window timeout for this question.",
                questionId, context.RunId);
            return false;
        }
    }

    private async Task TryMarkDurableQuestionSuspendedAsync(ToolContext context, string questionId)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var url = $"{context.SessionBaseUrl.TrimEnd('/')}/api/questions/{Uri.EscapeDataString(questionId)}/suspend";
            using var response = await client.PostAsync(url, content: null, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug(
                    "user_question {QuestionId} suspend marker returned {Status}.",
                    questionId, (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "user_question {QuestionId} suspend marker failed.", questionId);
        }
    }

    private static IReadOnlyList<QuestionDescriptor> ParseQuestions(JsonElement array, int maxOptionsPerQuestion)
    {
        var result = new List<QuestionDescriptor>(array.GetArrayLength());
        foreach (var element in array.EnumerateArray())
        {
            var header = element.TryGetProperty("header", out var headerProp) && headerProp.ValueKind == JsonValueKind.String
                ? headerProp.GetString() ?? string.Empty
                : string.Empty;
            var question = element.TryGetProperty("question", out var questionProp) && questionProp.ValueKind == JsonValueKind.String
                ? questionProp.GetString() ?? string.Empty
                : string.Empty;
            var type = element.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString() ?? string.Empty
                : string.Empty;
            var allowCustom = element.TryGetProperty("allowCustom", out var allowProp)
                && allowProp.ValueKind == JsonValueKind.True;

            if (string.IsNullOrWhiteSpace(header) || header.Length > MaxHeaderLength)
            {
                throw InvalidQuestion("question_header_invalid", $"user_question.header must be 1..{MaxHeaderLength} characters.", "questions[].header");
            }
            if (string.IsNullOrWhiteSpace(question) || question.Length > MaxQuestionLength)
            {
                throw InvalidQuestion("question_text_invalid", $"user_question.question must be 1..{MaxQuestionLength} characters.", "questions[].question");
            }
            if (type is not ("single" or "multiple" or "open"))
            {
                throw InvalidQuestion("question_type_invalid", "user_question.type must be one of: single, multiple, open.", "questions[].type");
            }

            IReadOnlyList<QuestionOption>? options = null;
            if (type is "single" or "multiple")
            {
                if (!element.TryGetProperty("options", out var optionsProp)
                    || optionsProp.ValueKind != JsonValueKind.Array
                    || optionsProp.GetArrayLength() < 1)
                {
                    throw InvalidQuestion("question_options_required", "A choice question requires a non-empty options array.", "questions[].options");
                }
                if (optionsProp.GetArrayLength() > maxOptionsPerQuestion)
                {
                    throw InvalidQuestion("too_many_question_options", $"user_question supports at most {maxOptionsPerQuestion} options per question.", "questions[].options");
                }
                var parsed = new List<QuestionOption>(optionsProp.GetArrayLength());
                foreach (var optionElement in optionsProp.EnumerateArray())
                {
                    var label = optionElement.TryGetProperty("label", out var labelProp) && labelProp.ValueKind == JsonValueKind.String
                        ? labelProp.GetString() ?? string.Empty
                        : string.Empty;
                    if (string.IsNullOrWhiteSpace(label) || label.Length > MaxOptionLabelLength)
                    {
                        throw InvalidQuestion("question_option_label_invalid", $"user_question option label must be 1..{MaxOptionLabelLength} characters.", "questions[].options[].label");
                    }
                    var description = optionElement.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
                        ? descProp.GetString()
                        : null;
                    parsed.Add(new QuestionOption(label, description));
                }
                options = parsed;
            }

            result.Add(new QuestionDescriptor(header, question, type, options, allowCustom));
        }
        return result;
    }

    private static string Serialize(UserQuestionResolution resolution)
    {
        return JsonSerializer.Serialize(new UserQuestionResult(
            Status: resolution.Status switch
            {
                UserQuestionStatus.Answered => "answered",
                UserQuestionStatus.Timeout => "timeout",
                UserQuestionStatus.Dismissed => "dismissed",
                UserQuestionStatus.UnsupportedChannel => "unsupported_channel",
                _ => "dismissed"
            },
            Answers: resolution.Answers), WebOptions);
    }

    /// <summary>
    /// The interactive window must stay below the tool's catalog TimeoutMs
    /// (600 s): ToolExecutor cancels the whole tool call at that point, and the
    /// suspension path — not the executor timeout — has to win the race.
    /// </summary>
    private const int MaxInteractiveWaitMs = 570_000;
    private const int DefaultInteractiveWaitMs = 120_000;

    private int ResolveInteractiveWaitMs()
    {
        if (int.TryParse(config["OpenParrot:UserQuestion:InteractiveWaitMs"], out var parsed) && parsed >= 0)
        {
            return Math.Min(parsed, MaxInteractiveWaitMs);
        }

        // Deprecated key: TimeoutMs used to bound the whole wait. Honor it as
        // the window length (capped) so existing operator configs keep working.
        if (int.TryParse(config["OpenParrot:UserQuestion:TimeoutMs"], out var legacy) && legacy > 0)
        {
            return Math.Min(legacy, MaxInteractiveWaitMs);
        }

        return DefaultInteractiveWaitMs;
    }

    private (int MaxQuestionsPerCall, int MaxOptionsPerQuestion, int MaxPendingPerRun, int InteractiveWaitMs) ResolveLimits()
    {
        return (
            MaxQuestionsPerCall: ResolveClampedInt(config["OpenParrot:UserQuestion:MaxQuestionsPerCall"], defaultValue: 8, min: 1, max: 32),
            MaxOptionsPerQuestion: ResolveClampedInt(config["OpenParrot:UserQuestion:MaxOptionsPerQuestion"], defaultValue: 10, min: 1, max: 32),
            MaxPendingPerRun: ResolveClampedInt(config["OpenParrot:UserQuestion:MaxPendingPerRun"], defaultValue: 4, min: 1, max: 64),
            InteractiveWaitMs: ResolveInteractiveWaitMs());
    }

    private int ResolveClampedInt(string? raw, int defaultValue, int min, int max)
    {
        return int.TryParse(raw, out var parsed) && parsed > 0
            ? Math.Clamp(parsed, min, max)
            : defaultValue;
    }

    private int CountPendingForRun(string runId)
    {
        var count = 0;
        foreach (var entry in registry.SnapshotForCounting())
        {
            if (string.Equals(entry.RunId, runId, StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    private static ToolUsageException InvalidQuestion(string code, string message, string argumentPath) => new(
        code,
        ToolExecutionFailureKind.InvalidArguments,
        message,
        argumentPath,
        "Retry user_question with values that satisfy its current schema and limits.");

    private async Task PersistSessionMessageAsync(ToolContext context, SessionMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var ownerAgentId = context.DelegationOwnerAgentId ?? context.AgentId;
            var url = $"{context.SessionBaseUrl.TrimEnd('/')}/api/sessions/{Uri.EscapeDataString(ownerAgentId)}/messages";
            using var response = await client.PostAsJsonAsync(url, message, WebOptions, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug(
                    "user_question session persistence returned {Status} for run {RunId}.",
                    (int)response.StatusCode, context.RunId);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "user_question session persistence failed for run {RunId}.", context.RunId);
        }
    }
}

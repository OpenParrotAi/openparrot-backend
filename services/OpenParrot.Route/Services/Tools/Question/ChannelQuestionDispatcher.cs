using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Tools.Question;

/// <summary>
/// Serializes a <c>user_question</c> payload into the inline-keyboard markup
/// that Telegram expects on a <c>sendMessage</c> call (only for the
/// <see cref="ChannelKind.Telegram"/> channel) and POSTs the resulting
/// <see cref="ChannelQuestionDeliveryRequest"/> to Connect for any
/// non-<see cref="ChannelKind.Schedule"/> channel so the client-facing
/// answer endpoint can resolve the question.
/// </summary>
public interface IChannelQuestionDispatcher
{
    /// <summary>Best-effort. Returns true on accepted (202), false on any failure.</summary>
    Task<bool> DispatchAsync(
        ChannelKind channel,
        string runId,
        string agentId,
        string userId,
        long chatId,
        IReadOnlyList<QuestionDescriptor> questions,
        string questionId,
        CancellationToken cancellationToken);

    long? ResolveTelegramChatIdForUser(string agentId, string userId);
}

public sealed class ChannelQuestionDispatcher : IChannelQuestionDispatcher
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServiceEndpoints _endpoints;
    private readonly RouteSettingsClient _settingsClient;
    private readonly ILogger<ChannelQuestionDispatcher> _logger;

    public ChannelQuestionDispatcher(
        IHttpClientFactory httpClientFactory,
        ServiceEndpoints endpoints,
        RouteSettingsClient settingsClient,
        ILogger<ChannelQuestionDispatcher> logger)
    {
        _httpClientFactory = httpClientFactory;
        _endpoints = endpoints;
        _settingsClient = settingsClient;
        _logger = logger;
    }

    public long? ResolveTelegramChatIdForUser(string agentId, string userId)
    {
        if (long.TryParse(userId, out var directChatId) && directChatId > 0)
        {
            return directChatId;
        }

        var binding = _settingsClient.GetTelegramRuntimeBinding(agentId);
        var mapped = binding?.AllowedUsers?
            .FirstOrDefault(entry => string.Equals(entry.UserId, userId, StringComparison.Ordinal))?
            .ChatId;
        return mapped is > 0 ? mapped : null;
    }

    public async Task<bool> DispatchAsync(
        ChannelKind channel,
        string runId,
        string agentId,
        string userId,
        long chatId,
        IReadOnlyList<QuestionDescriptor> questions,
        string questionId,
        CancellationToken cancellationToken)
    {
        if (channel == ChannelKind.Schedule)
        {
            return false;
        }

        try
        {
            object? markup = null;
            string text;
            if (channel == ChannelKind.Telegram)
            {
                var built = BuildTelegramPayload(questions, questionId);
                text = built.Text;
                markup = built.Markup;
            }
            else
            {
                text = BuildPlainTextPayload(questions);
            }

            var request = new ChannelQuestionDeliveryRequest(
                Channel: channel,
                AgentId: agentId,
                ChatId: channel == ChannelKind.Telegram ? chatId : 0L,
                Text: text,
                ParseMode: channel == ChannelKind.Telegram ? null : null,
                QuestionId: questionId,
                RunId: runId,
                Questions: questions,
                ReplyMarkup: markup,
                UserId: userId);
            var url = $"{_endpoints.ConnectBaseUrl}/api/channels/{channel.ToString().ToLowerInvariant()}/questions";
            var client = _httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            using var response = await client.PostAsJsonAsync(url, request, WebOptions, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "user_question delivery to Connect failed with status {Status} for question {QuestionId} on channel {Channel}.",
                    (int)response.StatusCode, questionId, channel);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "user_question delivery to Connect threw for question {QuestionId} on channel {Channel}.", questionId, channel);
            return false;
        }
    }

    private static string BuildPlainTextPayload(IReadOnlyList<QuestionDescriptor> questions)
    {
        var sb = new System.Text.StringBuilder();
        for (var qi = 0; qi < questions.Count; qi++)
        {
            var q = questions[qi];
            sb.Append("[").Append(qi + 1).Append("] ").Append(q.Header).Append(" — ").AppendLine(q.Question);
            if (q.Type == "single" || q.Type == "multiple")
            {
                if (q.Options is not null)
                {
                    foreach (var (opt, oi) in q.Options.Select((o, i) => (o, i)))
                    {
                        sb.Append("    ").Append(qi + 1).Append('.').Append(oi + 1).Append(' ').AppendLine(opt.Label);
                    }
                }
                if (q.AllowCustom)
                {
                    sb.Append("    * custom").AppendLine();
                }
            }
            else
            {
                sb.AppendLine("    (free text answer)");
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Renders the questions as a single Telegram message body plus an inline
    /// keyboard markup. Each question gets a numbered block; for "single" and
    /// "multiple" types an inline_keyboard row is emitted, with a final "Done"
    /// row for multi-select. For "open" types, only the text body is rendered
    /// and the user answers with a follow-up plain-text message.
    /// </summary>
    public static (string Text, object Markup) BuildTelegramPayload(
        IReadOnlyList<QuestionDescriptor> questions,
        string questionId)
    {
        var textBuilder = new System.Text.StringBuilder();
        var rows = new List<object>();

        for (var qi = 0; qi < questions.Count; qi++)
        {
            var question = questions[qi];
            textBuilder.Append("*").Append(qi + 1).Append(". ").Append(EscapeMarkdown(question.Header)).AppendLine("*");
            textBuilder.AppendLine(question.Question);

            if (question.Type == "open")
            {
                textBuilder.AppendLine("_Reply with your answer._");
                textBuilder.AppendLine();
                continue;
            }

            var optionLabels = question.Options?.ToArray() ?? Array.Empty<QuestionOption>();
            for (var oi = 0; oi < optionLabels.Length; oi++)
            {
                var label = optionLabels[oi].Label;
                textBuilder.Append("  ").Append(qi + 1).Append('.').Append(oi + 1).Append(' ').AppendLine(label);
            }
            if (question.AllowCustom)
            {
                textBuilder.Append("  ").Append(qi + 1).Append(".x ").AppendLine("Type your own answer");
            }
            textBuilder.AppendLine();

            // Inline keyboard: one row per question with all options.
            var row = new List<object>();
            for (var oi = 0; oi < optionLabels.Length; oi++)
            {
                var callbackData = BuildCallbackData(questionId, qi, oi);
                row.Add(new
                {
                    text = optionLabels[oi].Label,
                    callback_data = callbackData
                });
            }
            if (optionLabels.Length > 0)
            {
                rows.Add(row);
            }
            if (question.Type == "multiple")
            {
                rows.Add(new List<object>
                {
                    new { text = "✓ Done", callback_data = $"q:{questionId}|done|q:{qi}" }
                });
            }
            if (question.AllowCustom)
            {
                rows.Add(new List<object>
                {
                    new { text = "Type your own answer", callback_data = $"q:{questionId}|free|q:{qi}" }
                });
            }
        }

        if (rows.Count == 0)
        {
            // All questions are open: no markup needed.
            return (textBuilder.ToString().TrimEnd(), new { inline_keyboard = Array.Empty<object>() });
        }

        return (textBuilder.ToString().TrimEnd(), new { inline_keyboard = rows });
    }

    private static string BuildCallbackData(string questionId, int questionIndex, int optionIndex)
    {
        // Telegram limits callback_data to 64 bytes. We use a compact form:
        //   q:{questionId}|opt|q:{questionIndex}:{optionIndex}
        return $"q:{questionId}|opt|q:{questionIndex}:{optionIndex}";
    }

    private static string EscapeMarkdown(string text)
    {
        return text
            .Replace("\\", "\\\\")
            .Replace("_", "\\_")
            .Replace("*", "\\*")
            .Replace("`", "\\`")
            .Replace("[", "\\[");
    }
}

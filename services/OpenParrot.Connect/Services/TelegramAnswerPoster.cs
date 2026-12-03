using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

/// <summary>
/// Helper that knows how to POST a user's <c>user_question</c> answer to the
/// Route answer endpoint. Kept separate from <see cref="TelegramPollingService"/>
/// so the polling loop stays readable.
/// </summary>
public sealed class TelegramAnswerPoster(
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    ILogger<TelegramAnswerPoster> logger)
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<bool> PostAsync(string runId, string questionId, TelegramQuestionAnswerRequest answer, CancellationToken cancellationToken)
    {
        try
        {
            var routeBaseUrl = config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";
            var url = $"{routeBaseUrl.TrimEnd('/')}/api/route/runs/{Uri.EscapeDataString(runId)}/questions/{Uri.EscapeDataString(questionId)}/answer";
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            using var response = await client.PostAsJsonAsync(url, answer, WebOptions, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Posting user_question answer to Route failed with status {Status} for question {QuestionId} run {RunId}.",
                    (int)response.StatusCode, questionId, runId);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Posting user_question answer to Route threw for question {QuestionId}.", questionId);
            return false;
        }
    }
}

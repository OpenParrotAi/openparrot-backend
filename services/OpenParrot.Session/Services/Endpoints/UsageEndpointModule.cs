using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the <c>POST /api/usage</c> route. Records a single LLM call's
/// token and cost metrics, which feed the statistics endpoints.
/// </summary>
internal sealed class UsageEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/usage", async (
            UsageRecordSubmission submission,
            StatisticsService stats,
            UserUsageLimitService limits,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(submission.UsageId) || string.IsNullOrWhiteSpace(submission.RunId)
                || string.IsNullOrWhiteSpace(submission.StepId) || string.IsNullOrWhiteSpace(submission.AgentId)
                || string.IsNullOrWhiteSpace(submission.Provider) || string.IsNullOrWhiteSpace(submission.Model))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid usage record",
                    extensions: new Dictionary<string, object?> { ["code"] = "usage_record_invalid" });
            }

            try
            {
                var entity = await stats.AddUsageRecordAsync(submission, cancellationToken);
                await limits.EvaluateAndNotifyAsync(submission.UserId, cancellationToken);
                return Results.Created($"/api/usage/{entity.UsageId}", new { entity.UsageId });
            }
            catch (ArgumentException)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid usage record",
                    extensions: new Dictionary<string, object?> { ["code"] = "usage_record_invalid" });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("AddUsageRecord")
        .WithOpenParrot(m =>
        {
            m.Summary = "Append a provider-usage record";
            m.Description = "Records a single LLM call's token and cost metrics. Feeds the statistics endpoints.";
            m.Tags = new List<string> { "usage" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });
    }
}

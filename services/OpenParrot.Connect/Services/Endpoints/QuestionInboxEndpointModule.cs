using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns <c>GET /api/questions/pending</c>: the durable inbox of unanswered
/// agent questions for the calling user. Tauri desktop and mobile clients
/// reconcile against this on start and on their notification poll so a
/// pending question can never be lost — it stays here until the user answers,
/// skips, or stops the waiting run.
/// </summary>
internal sealed class QuestionInboxEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/questions/pending", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            string? userId,
            string? agentId,
            int? limit,
            string? cursor,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            userId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, userId);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/questions?userId={Uri.EscapeDataString(userId)}"
                + $"&state={PendingQuestionState.Pending}"
                + (limit.HasValue ? $"&limit={limit.Value}" : string.Empty)
                + (string.IsNullOrWhiteSpace(cursor) ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}")
                + (string.IsNullOrWhiteSpace(agentId) ? string.Empty : $"&agentId={Uri.EscapeDataString(agentId)}");
            return (IResult)await ForwardingHelpers.ForwardSessionGetAsync<PendingQuestionListResponse>(httpClientFactory, config, url, cancellationToken);
        })
        .WithName("ListPendingQuestionsViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "List the calling user's unanswered agent questions";
            m.Description = "Durable inbox for user_question prompts. Ordered oldest-first; `?agentId` filters by the effective user-facing owner (falling back to the asking agent for legacy rows), while Session applies the configured page limits.";
            m.Tags = new List<string> { "user-question" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
}

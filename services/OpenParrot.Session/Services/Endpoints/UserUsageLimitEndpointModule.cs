using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

internal sealed class UserUsageLimitEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/usage-limits/users/{userId}", async (
            string userId,
            UserUsageLimitService limits,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await limits.GetStatusAsync(userId, cancellationToken));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .RequireScope(OpenParrotCapabilities.SessionUsageAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get user usage limit status";
            m.Description = "Returns the user's configured monthly agent-usage limit and month-to-date usage.";
            m.Tags = new List<string> { "usage-limits" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionUsageAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapPut("/api/usage-limits/users/{userId}", async (
            string userId,
            UserUsageLimitUpsert request,
            UserUsageLimitService limits,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await limits.UpsertAsync(userId, request, cancellationToken));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .RequireScope(OpenParrotCapabilities.SessionUsageAdmin, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("UpsertUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Set user usage limit";
            m.Description = "Configures a monthly per-user agent usage limit. Use `Unlimited` to remove the limit.";
            m.Tags = new List<string> { "usage-limits" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionUsageAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/usage-limits/users/{userId}/reset", async (
            string userId,
            UserUsageLimitService limits,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await limits.ResetAsync(userId, cancellationToken));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .RequireScope(OpenParrotCapabilities.SessionUsageAdmin, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("ResetUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Reset user usage limit period";
            m.Description = "Starts a fresh usage period for the current UTC month by recording `lastManualResetAt`.";
            m.Tags = new List<string> { "usage-limits" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionUsageAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });
    }
}

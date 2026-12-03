using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the statistics routes:
/// <list type="bullet">
///   <item><c>GET /api/statistics/overview</c></item>
///   <item><c>GET /api/statistics/usage/by-provider</c></item>
///   <item><c>GET /api/statistics/usage/by-agent</c></item>
///   <item><c>GET /api/statistics/usage/by-user</c></item>
///   <item><c>GET /api/statistics/usage/timeseries</c></item>
///   <item><c>GET /api/statistics/providers/budgets</c></item>
/// </list>
/// </summary>
internal sealed class StatisticsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/statistics/overview", async (
            StatisticsService stats,
            SessionPolicyOptions policy,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken cancellationToken) =>
        {
            var (rangeFrom, rangeTo) = StatisticsQueryHelpers.ResolveRange(from, to, policy.MaximumStatisticsRangeDays);
            return Results.Ok(await stats.GetOverviewAsync(rangeFrom, rangeTo, cancellationToken));
        })
        .Produces<StatisticsOverview>()
        .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetStatisticsOverview")
        .WithOpenParrot(m =>
        {
            m.Summary = "Aggregate usage overview (totals, costs, success rate)";
            m.Description = "Supports `?from&to` (defaults: last 30 days). Returns counts and cost rollups.";
            m.Tags = new List<string> { "statistics" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/statistics/usage/by-provider", async (
            StatisticsService stats,
            SessionPolicyOptions policy,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken cancellationToken) =>
        {
            var (rangeFrom, rangeTo) = StatisticsQueryHelpers.ResolveRange(from, to, policy.MaximumStatisticsRangeDays);
            return Results.Ok(await stats.GetUsageByProviderAsync(rangeFrom, rangeTo, cancellationToken));
        })
        .Produces<IReadOnlyList<StatisticsProviderUsage>>()
        .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetUsageByProvider")
        .WithOpenParrot(m =>
        {
            m.Summary = "Usage grouped by provider";
            m.Description = "Token and cost aggregates per provider, optionally filtered by `?from&to`.";
            m.Tags = new List<string> { "statistics", "usage" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/statistics/usage/by-agent", async (
            StatisticsService stats,
            SessionPolicyOptions policy,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken cancellationToken) =>
        {
            var (rangeFrom, rangeTo) = StatisticsQueryHelpers.ResolveRange(from, to, policy.MaximumStatisticsRangeDays);
            return Results.Ok(await stats.GetUsageByAgentAsync(rangeFrom, rangeTo, cancellationToken));
        })
        .Produces<IReadOnlyList<StatisticsAgentUsage>>()
        .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetUsageByAgent")
        .WithOpenParrot(m =>
        {
            m.Summary = "Usage grouped by agent";
            m.Description = "Token and cost aggregates per agent, optionally filtered by `?from&to`.";
            m.Tags = new List<string> { "statistics", "usage" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/statistics/usage/by-user", async (
            StatisticsService stats,
            SessionPolicyOptions policy,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken cancellationToken) =>
        {
            var (rangeFrom, rangeTo) = StatisticsQueryHelpers.ResolveRange(from, to, policy.MaximumStatisticsRangeDays);
            return Results.Ok(await stats.GetUsageByUserAsync(rangeFrom, rangeTo, cancellationToken));
        })
        .Produces<IReadOnlyList<StatisticsUserUsage>>()
        .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetUsageByUser")
        .WithOpenParrot(m =>
        {
            m.Summary = "Usage grouped by user";
            m.Description = "Token and cost aggregates per user, optionally filtered by `?from&to`.";
            m.Tags = new List<string> { "statistics", "usage" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/statistics/usage/timeseries", async (
            StatisticsService stats,
            SessionPolicyOptions policy,
            DateTimeOffset? from,
            DateTimeOffset? to,
            string? bucket,
            CancellationToken cancellationToken) =>
        {
            var (rangeFrom, rangeTo) = StatisticsQueryHelpers.ResolveRange(from, to, policy.MaximumStatisticsRangeDays);
            return Results.Ok(await stats.GetUsageTimeseriesAsync(rangeFrom, rangeTo, bucket ?? "day", cancellationToken));
        })
        .Produces<IReadOnlyList<StatisticsTimePoint>>()
        .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetUsageTimeseries")
        .WithOpenParrot(m =>
        {
            m.Summary = "Usage timeseries (token counts over time)";
            m.Description = "Bucket size via `?bucket=hour|day|week` (default `day`). Optionally filtered by `?from&to`.";
            m.Tags = new List<string> { "statistics", "usage" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/statistics/providers/budgets", async (
            StatisticsService stats,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await stats.GetProviderBudgetsAsync(config, cancellationToken));
        })
        .Produces<IReadOnlyList<StatisticsProviderBudget>>()
        .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetProviderBudgets")
        .WithOpenParrot(m =>
        {
            m.Summary = "Per-provider budget consumption snapshot";
            m.Description = "Returns the configured monthly cap and current consumption for every provider that " +
                            "has a budget configured.";
            m.Tags = new List<string> { "statistics", "budgets" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });
    }
}

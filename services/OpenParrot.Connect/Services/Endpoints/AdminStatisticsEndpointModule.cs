using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/admin/statistics/*</c> admin routes. All routes are
/// admin-gated and forward to the Session service. The provider-budgets
/// route additionally merges in Connect-side
/// <see cref="ProviderSettingsRecord.MonthlyMoneyCap"/>/<c>MonthlyTokenCap</c>
/// so the admin UI sees the authoritative cap values without a second
/// round-trip.
/// </summary>
internal sealed class AdminStatisticsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        MapOverviewEndpoint(routes);
        MapUsageEndpoints(routes);
        MapProviderBudgetsEndpoint(routes);
    }

    private static void MapOverviewEndpoint(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/statistics/overview", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken ct) =>
        {
            var auth = StatisticsHelpers.AuthorizeAdminStatistics(httpContext, config);
            if (auth is not null)
            {
                return auth;
            }

            var url = StatisticsHelpers.AppendStatisticsRange($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/statistics/overview", from, to);
            return await ForwardingHelpers.ForwardSessionGetAsync<StatisticsOverview>(httpClientFactory, config, url, ct);
        })
        .Produces<StatisticsOverview>()
        .WithName("ProxyStatisticsOverview")
        .WithOpenParrot(m =>
        {
            m.AdminOnly = true;
            m.Summary = "List statistics overview";
            m.Tags = new List<string>
            {
                "statistics",
            };
        });
    }

    private static void MapUsageEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/statistics/usage/by-provider", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken ct) =>
        {
            var auth = StatisticsHelpers.AuthorizeAdminStatistics(httpContext, config);
            if (auth is not null)
            {
                return auth;
            }

            var url = StatisticsHelpers.AppendStatisticsRange($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/statistics/usage/by-provider", from, to);
            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<StatisticsProviderUsage>>(httpClientFactory, config, url, ct);
        })
        .Produces<IReadOnlyList<StatisticsProviderUsage>>()
        .WithName("ProxyStatisticsUsageByProvider")
        .WithOpenParrot(m =>
        {
            m.AdminOnly = true;
            m.Summary = "List statistics usage by-provider";
            m.Tags = new List<string>
            {
                "statistics",
            };
        });

        routes.MapGet("/api/admin/statistics/usage/by-agent", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken ct) =>
        {
            var auth = StatisticsHelpers.AuthorizeAdminStatistics(httpContext, config);
            if (auth is not null)
            {
                return auth;
            }

            var url = StatisticsHelpers.AppendStatisticsRange($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/statistics/usage/by-agent", from, to);
            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<StatisticsAgentUsage>>(httpClientFactory, config, url, ct);
        })
        .Produces<IReadOnlyList<StatisticsAgentUsage>>()
        .WithName("ProxyStatisticsUsageByAgent")
        .WithOpenParrot(m =>
        {
            m.AdminOnly = true;
            m.Summary = "List statistics usage by-agent";
            m.Tags = new List<string>
            {
                "statistics",
            };
        });

        routes.MapGet("/api/admin/statistics/usage/by-user", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            DateTimeOffset? from,
            DateTimeOffset? to,
            CancellationToken ct) =>
        {
            var auth = StatisticsHelpers.AuthorizeAdminStatistics(httpContext, config);
            if (auth is not null)
            {
                return auth;
            }

            var url = StatisticsHelpers.AppendStatisticsRange($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/statistics/usage/by-user", from, to);
            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<StatisticsUserUsage>>(httpClientFactory, config, url, ct);
        })
        .Produces<IReadOnlyList<StatisticsUserUsage>>()
        .WithName("ProxyStatisticsUsageByUser")
        .WithOpenParrot(m =>
        {
            m.AdminOnly = true;
            m.Summary = "List statistics usage by-user";
            m.Tags = new List<string>
            {
                "statistics",
            };
        });

        routes.MapGet("/api/admin/statistics/usage/timeseries", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            DateTimeOffset? from,
            DateTimeOffset? to,
            string? bucket,
            CancellationToken ct) =>
        {
            var auth = StatisticsHelpers.AuthorizeAdminStatistics(httpContext, config);
            if (auth is not null)
            {
                return auth;
            }

            var extra = string.IsNullOrWhiteSpace(bucket) ? null : $"bucket={Uri.EscapeDataString(bucket)}";
            var url = StatisticsHelpers.AppendStatisticsRange($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/statistics/usage/timeseries", from, to, extra);
            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<StatisticsTimePoint>>(httpClientFactory, config, url, ct);
        })
        .Produces<IReadOnlyList<StatisticsTimePoint>>()
        .WithName("ProxyStatisticsUsageTimeseries")
        .WithOpenParrot(m =>
        {
            m.AdminOnly = true;
            m.Summary = "List statistics usage timeseries";
            m.Tags = new List<string>
            {
                "statistics",
            };
        });
    }

    private static void MapProviderBudgetsEndpoint(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/statistics/providers/budgets", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var auth = StatisticsHelpers.AuthorizeAdminStatistics(httpContext, config);
            if (auth is not null)
            {
                return auth;
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/statistics/providers/budgets";
            var response = await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<StatisticsProviderBudget>>(httpClientFactory, config, url, ct);
            if (response is not IValueHttpResult valueResult || valueResult.Value is not IReadOnlyList<StatisticsProviderBudget> budgets)
            {
                return response;
            }

            var providerSettings = await gateway.ListProviderSettingsAsync(ct);
            var settingsByProvider = providerSettings.ToDictionary(item => item.Provider.ToString(), StringComparer.OrdinalIgnoreCase);
            var merged = budgets.Select(budget =>
            {
                if (!settingsByProvider.TryGetValue(budget.Provider, out var providerSetting))
                {
                    return budget;
                }

                var monthlyMoneyCap = providerSetting.MonthlyMoneyCap ?? budget.MonthlyMoneyCap;
                var monthlyTokenCap = providerSetting.MonthlyTokenCap ?? budget.MonthlyTokenCap;
                var usedTokens = budget.UsedMonthToDateTokens;
                return budget with
                {
                    MonthlyMoneyCap = monthlyMoneyCap,
                    RemainingAmount = budget.UnavailableCostRecordCount > 0 ? null : monthlyMoneyCap is null
                        ? budget.RemainingAmount
                        : decimal.Round(monthlyMoneyCap.Value - budget.SpentMonthToDate, 6, MidpointRounding.AwayFromZero),
                    CapSource = providerSetting.MonthlyMoneyCap is null ? budget.CapSource : ProviderBudgetSource.Admin,
                    MonthlyTokenCap = monthlyTokenCap,
                    RemainingTokens = monthlyTokenCap is null ? budget.RemainingTokens : monthlyTokenCap.Value - usedTokens,
                    TokenCapSource = providerSetting.MonthlyTokenCap is null ? budget.TokenCapSource : ProviderBudgetSource.Admin,
                };
            }).ToArray();

            return Results.Ok(merged);
        })
        .Produces<IReadOnlyList<StatisticsProviderBudget>>()
        .WithName("ProxyStatisticsProviderBudgets")
        .WithOpenParrot(m =>
        {
            m.AdminOnly = true;
            m.Summary = "List statistics providers budgets";
            m.Tags = new List<string>
            {
                "statistics",
            };
        });
    }
}

using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class AdminComputeEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/compute/overview", async (HttpContext context, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, out _);
            return auth ?? await ForwardingHelpers.ForwardSessionGetAsync<ComputeOverview>(clients, config, $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/monitoring/overview", ct);
        }).WithName("ProxyComputeOverview").WithOpenParrot(Describe("Get compute overview"));

        routes.MapGet("/api/admin/compute/timeseries", async (HttpContext context, IHttpClientFactory clients, IConfiguration config,
            DateTimeOffset? from, DateTimeOffset? to, string? serviceKey, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, out _);
            if (auth is not null) return auth;
            var url = BuildUrl($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/monitoring/timeseries", from, to,
                ("serviceKey", serviceKey));
            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<ComputeTimeseriesPoint>>(clients, config, url, ct);
        }).WithName("ProxyComputeTimeseries").WithOpenParrot(Describe("Get compute time series"));

        routes.MapGet("/api/admin/compute/activity", async (HttpContext context, IHttpClientFactory clients, IConfiguration config,
            DateTimeOffset? from, DateTimeOffset? to, string? userId, string? agentId, string? channel, string? runId, int? limit, string? cursor, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, out _);
            if (auth is not null) return auth;
            var url = BuildUrl($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/monitoring/activity", from, to,
                ("userId", userId), ("agentId", agentId), ("channel", channel), ("runId", runId),
                ("limit", limit?.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("cursor", cursor));
            return await ForwardingHelpers.ForwardSessionGetAsync<CursorPage<ComputeActivityInterval>>(clients, config, url, ct);
        }).WithName("ProxyComputeActivity").WithOpenParrot(Describe("Correlate compute with user runs"));

        routes.MapGet("/api/admin/compute/alerts", async (HttpContext context, IHttpClientFactory clients, IConfiguration config,
            bool? unacknowledgedOnly, int? limit, string? cursor, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, out var principal);
            if (auth is not null) return auth;
            var url = BuildUrl($"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/monitoring/alerts", null, null,
                ("userId", principal!.UserId),
                ("unacknowledgedOnly", unacknowledgedOnly == true ? "true" : "false"),
                ("limit", limit?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("cursor", cursor));
            return await ForwardingHelpers.ForwardSessionGetAsync<ComputeAlertListResponse>(clients, config, url, ct);
        }).WithName("ProxyComputeAlerts").WithOpenParrot(Describe("List compute alerts"));

        routes.MapPost("/api/admin/compute/alerts/{eventId}/acknowledge", async (HttpContext context, string eventId,
            IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, out var principal, write: true);
            if (auth is not null) return auth;
            return await ForwardingHelpers.ForwardSessionWriteAsync<ComputeAlertAcknowledgeRequest, ComputeAlertAcknowledgeResult>(
                clients, config, HttpMethod.Post,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/monitoring/alerts/{Uri.EscapeDataString(eventId)}/acknowledge",
                new ComputeAlertAcknowledgeRequest(principal!.UserId!), ct);
        }).WithName("ProxyAcknowledgeComputeAlert").WithOpenParrot(Describe("Acknowledge a compute alert", write: true));
    }

    private static IResult? Authorize(HttpContext context, IConfiguration config, out OpenParrotPrincipal? principal, bool write = false)
    {
        var result = OpenParrotSecurity.Authorize(context, config, write ? OpenParrotSecurity.ScopeSessionsWrite : OpenParrotSecurity.ScopeSessionsRead);
        principal = OpenParrotPrincipal.From(context);
        if (result is not null) return result;
        return principal is null || principal.Kind != OpenParrotPrincipalKind.User || !principal.IsAdmin ? Results.StatusCode(StatusCodes.Status403Forbidden) : null;
    }

    private static Action<OpenParrotOperationMetadata> Describe(string summary, bool write = false) => operation =>
    {
        operation.Summary = summary;
        operation.Tags = ["monitoring", "admin"];
        operation.RequiredScopes.Add(write ? OpenParrotSecurity.ScopeSessionsWrite : OpenParrotSecurity.ScopeSessionsRead);
    };

    private static string BuildUrl(string baseUrl, DateTimeOffset? from, DateTimeOffset? to, params (string Key, string? Value)[] values)
    {
        var query = new List<string>();
        if (from.HasValue) query.Add($"from={Uri.EscapeDataString(from.Value.UtcDateTime.ToString("o"))}");
        if (to.HasValue) query.Add($"to={Uri.EscapeDataString(to.Value.UtcDateTime.ToString("o"))}");
        query.AddRange(values.Where(x => !string.IsNullOrWhiteSpace(x.Value)).Select(x => $"{x.Key}={Uri.EscapeDataString(x.Value!)}"));
        return query.Count == 0 ? baseUrl : $"{baseUrl}?{string.Join('&', query)}";
    }
}

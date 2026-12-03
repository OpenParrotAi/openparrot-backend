using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>Admin-only Route service diagnostics exposed through Connect.</summary>
internal sealed class AdminRouteEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/route/dead-letters", async (
            HttpContext context,
            string? agentId,
            int? limit,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = Authorize(context, config, write: false);
            if (denied is not null) return denied;
            var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/dead-letters";
            var query = new List<string>();
            if (!string.IsNullOrWhiteSpace(agentId)) query.Add($"agentId={Uri.EscapeDataString(agentId)}");
            if (limit is not null) query.Add($"limit={Math.Clamp(limit.Value, 1, 500)}");
            if (query.Count > 0) url += $"?{string.Join('&', query)}";
            return await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<JsonElement>>(clients, config, url, ct);
        }).WithName("AdminListRouteDeadLetters").WithOpenParrot(Describe("List Route dead letters"));

        routes.MapDelete("/api/admin/route/dead-letters", async (
            HttpContext context,
            string? agentId,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = Authorize(context, config, write: true);
            if (denied is not null) return denied;
            var suffix = string.IsNullOrWhiteSpace(agentId) ? string.Empty : $"?agentId={Uri.EscapeDataString(agentId)}";
            return await ForwardDeleteJsonAsync(
                clients,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/dead-letters{suffix}",
                ct);
        }).WithName("AdminDeleteRouteDeadLetters").WithOpenParrot(Describe("Delete Route dead letters", write: true));

        routes.MapDelete("/api/admin/route/dead-letters/{id:long}", async (
            HttpContext context,
            long id,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = Authorize(context, config, write: true);
            return denied ?? await ForwardingHelpers.ForwardSessionDeleteAsync(
                clients,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/dead-letters/{id}",
                ct);
        }).WithName("AdminDeleteRouteDeadLetter").WithOpenParrot(Describe("Delete a Route dead letter", write: true));

        routes.MapPost("/api/admin/route/dead-letters/{id:long}/replay", async (
            HttpContext context,
            long id,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = Authorize(context, config, write: true);
            return denied ?? await ForwardAcceptedAsync(
                clients,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/dead-letters/{id}/replay",
                "/api/admin/route/dead-letters",
                ct);
        }).WithName("AdminReplayRouteDeadLetter").WithOpenParrot(Describe("Replay a Route dead letter", write: true));

        routes.MapPost("/api/admin/route/dead-letters/replay", async (
            HttpContext context,
            string? agentId,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = Authorize(context, config, write: true);
            if (denied is not null) return denied;
            var suffix = string.IsNullOrWhiteSpace(agentId) ? string.Empty : $"?agentId={Uri.EscapeDataString(agentId)}";
            return await ForwardAcceptedAsync(
                clients,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/dead-letters/replay{suffix}",
                "/api/admin/route/dead-letters",
                ct);
        }).WithName("AdminReplayRouteDeadLetters").WithOpenParrot(Describe("Replay Route dead letters", write: true));

        routes.MapGet("/api/admin/route/plans/{planId}", async (
            HttpContext context,
            string planId,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = Authorize(context, config, write: false);
            return denied ?? await ForwardingHelpers.ForwardSessionGetAsync<DelegationPlanDocument>(
                clients,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plans/{Uri.EscapeDataString(planId)}",
                ct);
        }).WithName("AdminGetRoutePlan").WithOpenParrot(Describe("Get a Route delegation plan"));
    }

    private static IResult? Authorize(HttpContext context, IConfiguration config, bool write)
        => AdminAuthorizationHelpers.Authorize(context, config, OpenParrotCapabilities.RouteAdmin);

    private static async Task<IResult> ForwardAcceptedAsync(
        IHttpClientFactory clients,
        IConfiguration config,
        string url,
        string publicLocation,
        CancellationToken ct)
    {
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        using var response = await client.PostAsync(url, content: null, ct);
        if (!response.IsSuccessStatusCode)
        {
            return await ForwardingHelpers.ToForwardedResponseAsync(response, ct);
        }

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        return Results.Accepted(publicLocation, payload);
    }

    private static async Task<IResult> ForwardDeleteJsonAsync(
        IHttpClientFactory clients,
        IConfiguration config,
        string url,
        CancellationToken ct)
    {
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        using var response = await client.DeleteAsync(url, ct);
        return await ForwardingHelpers.ToForwardedResultAsync<JsonElement>(response, ct);
    }

    private static Action<OpenParrotOperationMetadata> Describe(string summary, bool write = false) => operation =>
    {
        operation.Summary = summary;
        operation.Tags = ["admin", "route"];
        operation.RequiredScopes.Add(OpenParrotCapabilities.RouteAdmin);
    };
}

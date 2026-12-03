using System.Net;
using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>User-visible, ownership-aware run diagnostics.</summary>
internal sealed class RunDiagnosticsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents/{agentId}/runs", async (
            HttpContext context,
            string agentId,
            int? limit,
            string? cursor,
            AgentSettingsGateway gateway,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = ConnectAuthorizationHelpers.AuthorizePublic(context, config, OpenParrotCapabilities.RunsRead);
            if (denied is not null) return denied;

            var principal = OpenParrotPrincipal.From(context);
            if (principal?.Kind == OpenParrotPrincipalKind.Client
                && !OpenParrotSecurity.ClientCanAccessAgent(principal, agentId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                var access = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(context, gateway, agentId, ct);
                if (access is not null) return access;
            }

            var client = ForwardingHelpers.CreateInternalClient(clients, config);
            var query = new List<string>();
            if (limit.HasValue) query.Add($"limit={limit.Value}");
            if (!string.IsNullOrWhiteSpace(cursor)) query.Add($"cursor={Uri.EscapeDataString(cursor)}");
            using var response = await client.GetAsync(
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/runs/by-agent/{Uri.EscapeDataString(agentId)}{(query.Count == 0 ? string.Empty : $"?{string.Join('&', query)}")}",
                ct);
            if (!response.IsSuccessStatusCode)
            {
                return await ForwardingHelpers.ToForwardedResponseAsync(response, ct);
            }

            var page = await response.Content.ReadFromJsonAsync<CursorPage<JobRunSummary>>(
                ForwardingHelpers.CreateSessionJsonOptions(),
                ct) ?? new CursorPage<JobRunSummary>([]);
            IReadOnlyList<JobRunSummary> runs = page.Items;
            if (principal?.Kind == OpenParrotPrincipalKind.Client)
            {
                runs = runs.Where(run =>
                    OpenParrotSecurity.ClientCanActForUser(principal, run.UserId)
                    && OpenParrotSecurity.ClientCanAccessAgent(principal, run.AgentId)).ToArray();
            }
            else if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                runs = runs.Where(run => string.Equals(run.UserId, principal.UserId, StringComparison.Ordinal)).ToArray();
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new CursorPage<JobRunSummary>(runs, page.NextCursor));
        }).WithName("ListAgentRunsViaConnect").WithOpenParrot(Describe("List runs for an agent"));

        routes.MapGet("/api/runs/{runId}", async (
            HttpContext context,
            string runId,
            AgentSettingsGateway gateway,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = ConnectAuthorizationHelpers.AuthorizePublic(context, config, OpenParrotCapabilities.RunsRead);
            if (denied is not null) return denied;
            var (access, run) = await GetAuthorizedRunAsync(context, runId, gateway, clients, config, ct);
            if (access is not null) return access;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(run);
        }).WithName("GetRunViaConnect").WithOpenParrot(Describe("Get a run"));

        routes.MapGet("/api/runs/{runId}/steps", async (
            HttpContext context,
            string runId,
            int? limit,
            string? cursor,
            AgentSettingsGateway gateway,
            IHttpClientFactory clients,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = ConnectAuthorizationHelpers.AuthorizePublic(context, config, OpenParrotCapabilities.RunsRead);
            if (denied is not null) return denied;
            var (access, _) = await GetAuthorizedRunAsync(context, runId, gateway, clients, config, ct);
            if (access is not null) return access;
            context.Response.Headers.CacheControl = "no-store";
            var query = limit is > 0 ? $"?limit={limit.Value}" : string.Empty;
            if (!string.IsNullOrWhiteSpace(cursor)) query += $"{(query.Length == 0 ? '?' : '&')}cursor={Uri.EscapeDataString(cursor)}";
            return await ForwardingHelpers.ForwardSessionGetAsync<CursorPage<RunStep>>(
                clients,
                config,
                $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/runs/{Uri.EscapeDataString(runId)}/steps{query}",
                ct);
        }).WithName("ListRunStepsViaConnect").WithOpenParrot(Describe("List steps for a run"));
    }

    private static async Task<(IResult? Access, Run? Run)> GetAuthorizedRunAsync(
        HttpContext context,
        string runId,
        AgentSettingsGateway gateway,
        IHttpClientFactory clients,
        IConfiguration config,
        CancellationToken ct)
    {
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        using var response = await client.GetAsync(
            $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/runs/{Uri.EscapeDataString(runId)}",
            ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return (Results.NotFound(), null);
        }
        if (!response.IsSuccessStatusCode)
        {
            return (await ForwardingHelpers.ToForwardedResponseAsync(response, ct), null);
        }

        var run = await response.Content.ReadFromJsonAsync<Run>(ForwardingHelpers.CreateSessionJsonOptions(), ct);
        if (run is null)
        {
            return (Results.StatusCode(StatusCodes.Status502BadGateway), null);
        }

        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind == OpenParrotPrincipalKind.Client)
        {
            if (!OpenParrotSecurity.ClientCanActForUser(principal, run.UserId)
                || !OpenParrotSecurity.ClientCanAccessAgent(principal, run.AgentId))
            {
                return (Results.NotFound(), null);
            }

            return (null, run);
        }

        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            if (string.IsNullOrWhiteSpace(principal.UserId))
            {
                return (Results.StatusCode(StatusCodes.Status403Forbidden), null);
            }
            if (!string.Equals(run.UserId, principal.UserId, StringComparison.Ordinal))
            {
                return (Results.NotFound(), null);
            }

            var assigned = await AgentAccessHelpers.EnsureAssignedAgentAccessAsync(context, gateway, run.AgentId, ct);
            if (assigned is not null)
            {
                return (assigned, null);
            }
        }

        return (null, run);
    }

    private static Action<OpenParrotOperationMetadata> Describe(string summary) => operation =>
    {
        operation.Summary = summary;
        operation.Tags = ["runs", "diagnostics"];
        operation.RequiredScopes.Add(OpenParrotCapabilities.RunsRead);
    };
}

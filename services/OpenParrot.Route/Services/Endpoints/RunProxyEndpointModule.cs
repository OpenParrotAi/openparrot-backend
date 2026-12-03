using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Route.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the run-related routes:
/// <list type="bullet">
///   <item><c>GET /api/route/runs/{runId}</c> \u2014 proxy to Session.</item>
///   <item><c>GET /api/route/runs/by-job/{agentId}/{jobId}</c> \u2014 proxy.</item>
///   <item><c>GET /api/route/runs/by-agent/{agentId}</c> \u2014 proxy.</item>
///   <item><c>GET /api/route/runs/{runId}/steps</c> \u2014 proxy.</item>
///   <item><c>GET /api/route/runs/{runId}/stream</c> \u2014 SSE stream of run
///         events from the in-memory hub.</item>
/// </list>
/// Connect enforces user-ownership before proxying, so authorization
/// here is scope-only.
/// </summary>
internal sealed class RunProxyEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        MapGetById(routes);
        MapGetByJob(routes);
        MapGetByAgent(routes);
        MapGetSteps(routes);
        MapStream(routes);
    }

    private static void MapGetById(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/runs/{runId}", async (
            HttpContext httpContext,
            string runId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(
                httpContext,
                config,
                OpenParrotCapabilities.RunsRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Connect]);
            if (authResult is not null)
            {
                return authResult;
            }

            var (error, run) = await GetAuthorizedRunAsync(httpContext, runId, httpClientFactory, config, cancellationToken);
            return error ?? Results.Ok(run!);
        })
        .WithName("GetRouteRun")
        .WithOpenParrot(m =>
        {
            m.Summary = "Proxy: fetch a run by id (from Session)";
            m.Description = "Pass-through to Session `/api/runs/{runId}`.";
            m.Tags = new List<string> { "route", "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RunsRead);
        });
    }

    private static void MapGetByJob(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/runs/by-job/{agentId}/{jobId}", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            int? limit,
            string? cursor,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(
                httpContext,
                config,
                OpenParrotCapabilities.RunsRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Connect]);
            if (authResult is not null)
            {
                return authResult;
            }

            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var query = limit is > 0 ? $"?limit={limit.Value}" : string.Empty;
            if (!string.IsNullOrWhiteSpace(cursor)) query += $"{(query.Length == 0 ? '?' : '&')}cursor={Uri.EscapeDataString(cursor)}";
            var result = await FetchAsync<CursorPage<JobRunSummary>>(
                httpClientFactory, config, $"{sessionBaseUrl.TrimEnd('/')}/api/runs/by-job/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(jobId)}{query}", cancellationToken);
            if (result.error is not null) return result.error;
            return Results.Ok(new CursorPage<JobRunSummary>(
                FilterRunsForActor(httpContext, result.payload!.Items), result.payload.NextCursor));
        })
        .WithName("GetRouteRunsByJob")
        .WithOpenParrot(m =>
        {
            m.Summary = "Proxy: list runs for a (agent, job) pair (from Session)";
            m.Tags = new List<string> { "route", "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RunsRead);
        });
    }

    private static void MapGetByAgent(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/runs/by-agent/{agentId}", async (
            HttpContext httpContext,
            string agentId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            int? limit,
            string? cursor,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(
                httpContext,
                config,
                OpenParrotCapabilities.RunsRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Connect]);
            if (authResult is not null)
            {
                return authResult;
            }

            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var query = limit is > 0 ? $"?limit={limit.Value}" : string.Empty;
            if (!string.IsNullOrWhiteSpace(cursor)) query += $"{(query.Length == 0 ? '?' : '&')}cursor={Uri.EscapeDataString(cursor)}";
            var result = await FetchAsync<CursorPage<JobRunSummary>>(
                httpClientFactory, config, $"{sessionBaseUrl.TrimEnd('/')}/api/runs/by-agent/{Uri.EscapeDataString(agentId)}{query}", cancellationToken);
            if (result.error is not null) return result.error;
            return Results.Ok(new CursorPage<JobRunSummary>(
                FilterRunsForActor(httpContext, result.payload!.Items), result.payload.NextCursor));
        })
        .WithName("GetRouteRunsByAgent")
        .WithOpenParrot(m =>
        {
            m.Summary = "Proxy: list runs for an agent (from Session)";
            m.Tags = new List<string> { "route", "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RunsRead);
        });
    }

    private static void MapGetSteps(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/runs/{runId}/steps", async (
            HttpContext httpContext,
            string runId,
            int? limit,
            string? cursor,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(
                httpContext,
                config,
                OpenParrotCapabilities.RunsRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Connect]);
            if (authResult is not null)
            {
                return authResult;
            }

            if (RequiresUserOwnershipCheck(httpContext))
            {
                var (runError, _) = await GetAuthorizedRunAsync(httpContext, runId, httpClientFactory, config, cancellationToken);
                if (runError is not null) return runError;
            }
            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var query = limit is > 0 ? $"?limit={limit.Value}" : string.Empty;
            if (!string.IsNullOrWhiteSpace(cursor)) query += $"{(query.Length == 0 ? '?' : '&')}cursor={Uri.EscapeDataString(cursor)}";
            return await RouteForwardingHelpers.ForwardSessionGetAsync<CursorPage<RunStep>>(httpClientFactory, config, $"{sessionBaseUrl.TrimEnd('/')}/api/runs/{Uri.EscapeDataString(runId)}/steps{query}", cancellationToken);
        })
        .WithName("GetRouteRunSteps")
        .WithOpenParrot(m =>
        {
            m.Summary = "Proxy: list run steps (from Session)";
            m.Tags = new List<string> { "route", "runs", "steps" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RunsRead);
        });
    }

    private static void MapStream(IEndpointRouteBuilder routes)
    {
        // SSE: live stream of run events (started / step / completed / failed) from the in-memory hub.
        // Authorization is scope-only at this edge \u2014 Connect enforces user-ownership before proxying.
        routes.MapGet("/api/route/runs/{runId}/stream", async (
            HttpContext httpContext,
            string runId,
            IRunEventHub hub,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.AuthorizeGatewayCapability(
                httpContext,
                config,
                OpenParrotCapabilities.RunsRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Connect]);
            if (authResult is not null)
            {
                await authResult.ExecuteAsync(httpContext);
                return;
            }

            var factory = httpContext.RequestServices.GetRequiredService<IHttpClientFactory>();
            using var subscription = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var events = hub.SubscribeAsync(runId, subscription.Token).GetAsyncEnumerator(subscription.Token);
            // Register before reading Session so a terminal event cannot fall between snapshot and subscription.
            var pending = events.MoveNextAsync().AsTask();
            try
            {
                var (runError, run) = await GetAuthorizedRunAsync(httpContext, runId, factory, config, cancellationToken);
                if (runError is not null)
                {
                    await runError.ExecuteAsync(httpContext);
                    return;
                }
                httpContext.Response.Headers.ContentType = "text/event-stream";
                httpContext.Response.Headers.CacheControl = "no-cache";
                httpContext.Response.Headers["X-Accel-Buffering"] = "no";
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
                async Task WriteAsync(string kind, object? payload)
                {
                    await httpContext.Response.WriteAsync($"event: {kind}\ndata: {JsonSerializer.Serialize(payload, options)}\n\n", cancellationToken);
                    await httpContext.Response.Body.FlushAsync(cancellationToken);
                }
                static string SnapshotKind(Run current) => current.Status switch
                {
                    RunStatus.Running => "run.started",
                    RunStatus.Completed => "run.completed",
                    RunStatus.WaitingForInput or RunStatus.WaitingForTool => "run.suspended",
                    _ => "run.failed"
                };
                await WriteAsync(SnapshotKind(run!), run);
                if (run!.Status != RunStatus.Running) return;

                var nextReconciliation = DateTimeOffset.UtcNow.AddSeconds(2);
                while (!cancellationToken.IsCancellationRequested)
                {
                    using var tick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delay = Task.Delay(TimeSpan.FromSeconds(2), tick.Token);
                    if (await Task.WhenAny(pending, delay) == pending)
                    {
                        tick.Cancel();
                        if (!await pending) return;
                        var evt = events.Current;
                        await WriteAsync(evt.Kind, evt.Payload);
                        if (evt.Kind is "run.completed" or "run.failed" or "run.cancelled" or "run.suspended") return;
                        pending = events.MoveNextAsync().AsTask();
                    }
                    if (DateTimeOffset.UtcNow < nextReconciliation) continue;
                    nextReconciliation = DateTimeOffset.UtcNow.AddSeconds(2);
                    var (error, current) = await GetAuthorizedRunAsync(httpContext, runId, factory, config, cancellationToken);
                    // A failed state lookup closes the stream; reconnect requires a fresh authorized Session lookup.
                    if (error is not null) return;
                    if (current!.Status != RunStatus.Running)
                    {
                        await WriteAsync(SnapshotKind(current), current);
                        return;
                    }
                    await httpContext.Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                    await httpContext.Response.Body.FlushAsync(cancellationToken);
                }
            }
            finally
            {
                subscription.Cancel();
                try { await pending; } catch (OperationCanceledException) when (subscription.IsCancellationRequested) { }
            }
        })
        .WithName("StreamRunEvents")
        .WithOpenParrot(m =>
        {
            m.Summary = "SSE: live run events";
            m.Description = "Server-Sent-Events stream of `started`/`step`/`completed`/`failed` events for the given " +
                            "`runId`. Single-host, best-effort live stream without durable replay or Last-Event-ID guarantees. " +
                            "An authorized Session snapshot is emitted on connection and reconciled periodically. " +
                            "Terminal or suspended persisted state closes the stream. Retrieve messages and steps from Session after reconnect.";
            m.Tags = new List<string> { "route", "runs", "stream" };
            m.RequiredScopes.Add(OpenParrotCapabilities.RunsRead);
        });
    }

    private static IReadOnlyList<JobRunSummary> FilterRunsForActor(HttpContext context, IReadOnlyList<JobRunSummary> runs)
    {
        var principal = OpenParrotPrincipal.From(context);
        return principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin
            ? runs.Where(run => string.Equals(run.UserId, principal.UserId, StringComparison.Ordinal)).ToArray()
            : runs;
    }

    private static bool RequiresUserOwnershipCheck(HttpContext context)
    {
        var principal = OpenParrotPrincipal.From(context);
        return principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin;
    }

    private static async Task<(IResult? error, Run? run)> GetAuthorizedRunAsync(
        HttpContext context,
        string runId,
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        CancellationToken cancellationToken)
    {
        var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
        var result = await FetchAsync<Run>(
            httpClientFactory,
            config,
            $"{sessionBaseUrl.TrimEnd('/')}/api/runs/{Uri.EscapeDataString(runId)}",
            cancellationToken);
        if (result.error is not null) return (result.error, null);

        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind == OpenParrotPrincipalKind.User
            && !principal.IsAdmin
            && !string.Equals(result.payload!.UserId, principal.UserId, StringComparison.Ordinal))
        {
            return (Results.NotFound(), null);
        }
        return (null, result.payload);
    }

    private static async Task<(IResult? error, T? payload)> FetchAsync<T>(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            using var response = await client.GetAsync(url, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return (Results.NotFound(), default);
            if (!response.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
                return (Results.Problem(detail: $"Session request failed: {details}", statusCode: StatusCodes.Status502BadGateway), default);
            }
            var payload = await response.Content.ReadFromJsonAsync<T>(RouteJsonOptions.CreateRouteJsonOptions(), cancellationToken);
            return payload is null
                ? (Results.Problem(detail: "Session returned an empty response.", statusCode: StatusCodes.Status502BadGateway), default)
                : (null, payload);
        }
        catch (Exception ex)
        {
            return (Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status502BadGateway), default);
        }
    }
}

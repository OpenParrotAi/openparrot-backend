using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/streams/runs/*</c> SSE routes. Both endpoints proxy a
/// Server-Sent-Events stream from the Route service to the caller. The
/// <c>by-correlation</c> variant first polls Session until the worker has
/// created the Run entity, then begins streaming.
/// </summary>
internal sealed class StreamsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        MapRunByIdStream(routes);
        MapRunByCorrelationStream(routes);
    }

    private static void MapRunByIdStream(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/streams/runs/{runId}", async (
            HttpContext httpContext,
            string runId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                await authResult.ExecuteAsync(httpContext);
                return;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var routeBaseUrl = UrlHelpers.ResolveRouteBaseUrl(config);
            var sessionBaseUrl = UrlHelpers.ResolveSessionBaseUrl(config);

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                using var checkClient = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
                using var runResp = await checkClient.GetAsync($"{sessionBaseUrl}/api/runs/{Uri.EscapeDataString(runId)}", ct);
                if (runResp.StatusCode == HttpStatusCode.NotFound)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!runResp.IsSuccessStatusCode)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
                    return;
                }
                var run = await runResp.Content.ReadFromJsonAsync<Run>(ForwardingHelpers.CreateSessionJsonOptions(), ct);
                if (run is null || run.UserId != principal.UserId)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            using var streamClient = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            streamClient.Timeout = Timeout.InfiniteTimeSpan;
            using var upstreamRequest = new HttpRequestMessage(HttpMethod.Get, $"{routeBaseUrl}/api/route/runs/{Uri.EscapeDataString(runId)}/stream");

            HttpResponseMessage upstream;
            try
            {
                upstream = await OpenStreamAsync(streamClient, upstreamRequest, config, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                httpContext.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                return;
            }
            catch (HttpRequestException)
            {
                httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            httpContext.Response.StatusCode = (int)upstream.StatusCode;
            httpContext.Response.Headers.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers["X-Accel-Buffering"] = "no";
            await httpContext.Response.Body.FlushAsync(ct);

            try
            {
                await using var upstreamStream = await upstream.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[4096];
                int read;
                while ((read = await upstreamStream.ReadAsync(buffer, ct)) > 0)
                {
                    await httpContext.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                    await httpContext.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                upstream.Dispose();
            }
        })
        .Produces(StatusCodes.Status504GatewayTimeout)
        .WithName("StreamRunViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runs runId";
            m.Description = "Volatile single-host SSE stream with an authorized persisted run snapshot. Terminal runs close the stream. Reconnect reconciles persisted state; Last-Event-ID does not provide replay. Opening the upstream stream has the configured internal HTTP budget (default 100 seconds); timeout returns 504.";
            m.Tags = new List<string>
            {
                "runs",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }

    private static void MapRunByCorrelationStream(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/streams/runs/by-correlation/{correlationId}", async (
            HttpContext httpContext,
            string correlationId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                await authResult.ExecuteAsync(httpContext);
                return;
            }

            if (string.IsNullOrWhiteSpace(correlationId))
            {
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var routeBaseUrl = UrlHelpers.ResolveRouteBaseUrl(config);
            var sessionBaseUrl = UrlHelpers.ResolveSessionBaseUrl(config);
            var sessionJson = ForwardingHelpers.CreateSessionJsonOptions();

            async Task WriteCommentAsync(string comment)
            {
                await httpContext.Response.WriteAsync($": {comment}\n\n", ct);
                await httpContext.Response.Body.FlushAsync(ct);
            }

            async Task WriteFailureAsync(string failureReason)
            {
                var payload = JsonSerializer.Serialize(new { failureReason }, sessionJson);
                await httpContext.Response.WriteAsync($"event: run.failed\ndata: {payload}\n\n", ct);
                await httpContext.Response.Body.FlushAsync(ct);
            }

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.Headers.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers["X-Accel-Buffering"] = "no";
            await httpContext.Response.Body.FlushAsync(ct);

            Run? run = null;
            using (var lookupClient = ForwardingHelpers.CreateInternalClient(httpClientFactory, config))
            {
                using var lookupBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lookupBudget.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
                    var lastKeepAliveAt = DateTimeOffset.MinValue;
                    while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
                    {
                        using var resp = await lookupClient.GetAsync($"{sessionBaseUrl}/api/runs/by-correlation/{Uri.EscapeDataString(correlationId)}", lookupBudget.Token);
                        if (resp.IsSuccessStatusCode)
                        {
                            run = await resp.Content.ReadFromJsonAsync<Run>(sessionJson, lookupBudget.Token);
                            if (run is not null)
                            {
                                break;
                            }
                        }

                        if (DateTimeOffset.UtcNow - lastKeepAliveAt >= TimeSpan.FromSeconds(1))
                        {
                            await WriteCommentAsync($"waiting for run correlationId={correlationId}");
                            lastKeepAliveAt = DateTimeOffset.UtcNow;
                        }

                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await WriteFailureAsync("The Session lookup did not respond within 30 seconds.");
                    return;
                }

            }

            if (run is null)
            {
                await WriteFailureAsync($"No run found for correlationId '{correlationId}' within 30 seconds.");
                return;
            }

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin && run.UserId != principal.UserId)
            {
                await WriteFailureAsync("Run not found.");
                return;
            }

            using var streamClient = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            streamClient.Timeout = Timeout.InfiniteTimeSpan;
            using var upstreamRequest = new HttpRequestMessage(HttpMethod.Get, $"{routeBaseUrl}/api/route/runs/{Uri.EscapeDataString(run.RunId)}/stream");

            HttpResponseMessage upstream;
            try
            {
                upstream = await OpenStreamAsync(streamClient, upstreamRequest, config, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await WriteFailureAsync("The Route event stream did not respond within the connection budget.");
                return;
            }
            catch (HttpRequestException)
            {
                await WriteFailureAsync("Unable to connect to the Route event stream.");
                return;
            }

            if (!upstream.IsSuccessStatusCode)
            {
                await WriteFailureAsync($"Route stream rejected the request with status {(int)upstream.StatusCode}.");
                upstream.Dispose();
                return;
            }

            await WriteCommentAsync($"resolved runId={run.RunId}");

            try
            {
                await using var upstreamStream = await upstream.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[4096];
                int read;
                while ((read = await upstreamStream.ReadAsync(buffer, ct)) > 0)
                {
                    await httpContext.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                    await httpContext.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                upstream.Dispose();
            }
        })
        .WithName("StreamRunByCorrelationViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runs by-correlation correlationId";
            m.Description = "Volatile SSE stream resolving the persisted run by correlation before streaming. No durable replay or Last-Event-ID guarantee. Upstream opening timeout emits run.failed and closes the stream.";
            m.Tags = new List<string>
            {
                "runs",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
    private static async Task<HttpResponseMessage> OpenStreamAsync(
        HttpClient client,
        HttpRequestMessage request,
        IConfiguration config,
        CancellationToken cancellationToken)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        opening.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(
            config.GetValue<int?>("OpenParrot:InternalHttpTimeoutSeconds") ?? 100, 1, 3600)));
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, opening.Token);
    }

}

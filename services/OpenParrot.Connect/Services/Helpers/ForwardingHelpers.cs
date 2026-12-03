using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Session / Route / generic HTTP forwarding helpers used by the agent
/// settings, task, message, and channel endpoints. These are the most
/// heavily reused helpers in the codebase (~50+ call sites). Kept static
/// in Phase A. Phase C will fold them into an <c>IConnectForwarder</c>
/// service backed by cached <c>HttpClient</c> instances and a shared
/// <c>JsonSerializerOptions</c>.
/// </summary>
internal static class ForwardingHelpers
{
    public static JsonSerializerOptions CreateSessionJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static HttpClient CreateInternalClient(IHttpClientFactory httpClientFactory, IConfiguration config) =>
        httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);

    public static async Task<bool> IsActiveHistoryCompressionResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return false;
        }
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (!payload.TryGetProperty("status", out var status) && !payload.TryGetProperty("Status", out status))
        {
            return false;
        }
        return status.ValueKind switch
        {
            JsonValueKind.String => status.GetString()?.ToLowerInvariant() is "queued" or "running",
            JsonValueKind.Number when status.TryGetInt32(out var numeric) => numeric is 0 or 1,
            _ => false
        };
    }

    public static AgentRequest SanitizeExternalAgentRequest(AgentRequest request) =>
        request with
        {
            WorkflowPlanId = null,
            WorkflowNodeId = null,
            WorkflowArtifactPlanId = null,
            WorkflowArtifactNodeId = null,
            DelegationOwnerAgentId = null,
            DelegationParent = null,
            Purpose = AgentRequestPurpose.Conversation,
            HistoryCompressionOperationId = null
        };

    public static async Task<IResult> ForwardSessionGetAsync<T>(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string url,
        CancellationToken cancellationToken)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        var response = await client.GetAsync(url, cancellationToken);
        return await ToForwardedResultAsync<T>(response, cancellationToken);
    }

    public static async Task<IResult> ForwardSessionWriteAsync<TRequest, TResponse>(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        HttpMethod method,
        string url,
        TRequest payload,
        CancellationToken cancellationToken,
        Func<TResponse, string>? createdLocation = null)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        using var message = new HttpRequestMessage(method, url)
        {
            Content = JsonContent.Create(payload)
        };

        var response = await client.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return await ToForwardedResponseAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadFromJsonAsync<TResponse>(CreateSessionJsonOptions(), cancellationToken);
        if (body is null)
        {
            return Results.StatusCode((int)response.StatusCode);
        }

        return response.StatusCode == System.Net.HttpStatusCode.Created && createdLocation is not null
            ? Results.Created(createdLocation(body), body)
            : Results.Ok(body);
    }

    public static async Task<IResult> ForwardRouteWriteAsync<TRequest, TResponse>(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        HttpMethod method,
        string url,
        TRequest payload,
        CancellationToken cancellationToken,
        Func<TResponse, string>? createdLocation = null)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        using var message = new HttpRequestMessage(method, url)
        {
            Content = JsonContent.Create(payload)
        };

        var response = await client.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return await ToForwardedResponseAsync(response, cancellationToken);
        }

        var body = await response.Content.ReadFromJsonAsync<TResponse>(CreateSessionJsonOptions(), cancellationToken);
        if (body is null)
        {
            return Results.StatusCode((int)response.StatusCode);
        }

        return response.StatusCode == System.Net.HttpStatusCode.Created && createdLocation is not null
            ? Results.Created(createdLocation(body), body)
            : Results.Ok(body);
    }

    public static async Task<IResult> ForwardSessionDeleteAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string url,
        CancellationToken cancellationToken)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        var response = await client.DeleteAsync(url, cancellationToken);
        return await ToForwardedResponseAsync(response, cancellationToken);
    }

    public static async Task<IResult> ToForwardedResultAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return Results.NoContent();
        }

        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<T>(CreateSessionJsonOptions(), cancellationToken);
            return body is null ? Results.StatusCode((int)response.StatusCode) : Results.Ok(body);
        }

        return await ToForwardedResponseAsync(response, cancellationToken);
    }

    public static async Task<IResult> ToForwardedResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return Results.NoContent();
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var detail = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();

        if (string.Equals(contentType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(detail))
        {
            return Results.Content(detail, contentType, statusCode: (int)response.StatusCode);
        }

        return response.StatusCode switch
        {
            System.Net.HttpStatusCode.NotFound => Results.NotFound(),
            System.Net.HttpStatusCode.BadRequest => Results.BadRequest(string.IsNullOrWhiteSpace(detail) ? "Request failed." : detail.Trim('"')),
            System.Net.HttpStatusCode.Conflict => Results.Conflict(string.IsNullOrWhiteSpace(detail) ? "Request failed." : detail.Trim('"')),
            System.Net.HttpStatusCode.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            System.Net.HttpStatusCode.Unauthorized => Results.Unauthorized(),
            _ => Results.Problem(statusCode: (int)response.StatusCode, detail: string.IsNullOrWhiteSpace(detail) ? response.ReasonPhrase : detail.Trim('"'))
        };
    }

    public static async Task<HttpResponseMessage> PostRouteRequestAsync(
        HttpClient client,
        string routeUrl,
        AgentRequest request,
        CancellationToken cancellationToken,
        bool preserveInternalRequestFields = false)
    {
        if (!preserveInternalRequestFields)
        {
            request = SanitizeExternalAgentRequest(request);
        }
        using var message = new HttpRequestMessage(HttpMethod.Post, routeUrl)
        {
            Content = JsonContent.Create(request)
        };

        var idempotencyKey = OpenParrotSecurity.NormalizeIdempotencyKey(request.CorrelationId);
        if (idempotencyKey is not null)
        {
            message.Headers.TryAddWithoutValidation(OpenParrotSecurity.IdempotencyKeyHeader, idempotencyKey);
        }

        return await client.SendAsync(message, cancellationToken);
    }

    public static async Task EmitAuditEventAsync(HttpClient client, string sessionBaseUrl, AuditEvent auditEvent, CancellationToken cancellationToken)
    {
        try
        {
            var auditUrl = $"{sessionBaseUrl.TrimEnd('/')}/api/audit/events";
            await client.PostAsJsonAsync(auditUrl, auditEvent, cancellationToken);
        }
        catch
        {
            // Audit is best effort and must not fail the main flow.
        }
    }

    public static string BuildTaskListUrl(IConfiguration config, string userId, string? agentId, AgentTaskStatus? status, int? limit, string? cursor)
    {
        var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/tasks?userId={Uri.EscapeDataString(userId)}";
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            url += $"&agentId={Uri.EscapeDataString(agentId)}";
        }

        if (status is not null)
        {
            url += $"&status={Uri.EscapeDataString(status.Value.ToString())}";
        }
        if (limit is > 0) url += $"&limit={limit.Value}";
        if (!string.IsNullOrWhiteSpace(cursor)) url += $"&cursor={Uri.EscapeDataString(cursor)}";

        return url;
    }

    public static string BuildTaskPrompt(AgentTask task)
        => AgentTaskPrompt.Build(task.Description);

    public static async Task<DelegationPlanTemplateDocument?> GetRouteDelegationPlanTemplateAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string templateId,
        CancellationToken cancellationToken)
        => await GetRouteDelegationPlanTemplateAsync(httpClientFactory, config, templateId, null, cancellationToken);

    public static async Task<DelegationPlanTemplateDocument?> GetRouteDelegationPlanTemplateAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string templateId,
        string? viewerUserId,
        CancellationToken cancellationToken)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        var response = await client.GetAsync(
            $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}?viewerUserId={Uri.EscapeDataString(viewerUserId ?? string.Empty)}",
            cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Delegation template lookup failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<DelegationPlanTemplateDocument>(CreateSessionJsonOptions(), cancellationToken);
    }

    public static async Task<DelegationPlanDocument?> GetRouteDelegationPlanAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string planId,
        CancellationToken cancellationToken)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        var response = await client.GetAsync(
            $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plans/{Uri.EscapeDataString(planId)}",
            cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Delegation plan lookup failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<DelegationPlanDocument>(CreateSessionJsonOptions(), cancellationToken);
    }

    public static async Task<AgentTask?> GetSessionTaskAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string taskId,
        string userId,
        CancellationToken cancellationToken)
    {
        var client = CreateInternalClient(httpClientFactory, config);
        var response = await client.GetAsync(
            $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/tasks/{Uri.EscapeDataString(taskId)}?userId={Uri.EscapeDataString(userId)}",
            cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Task lookup failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<AgentTask>(CreateSessionJsonOptions(), cancellationToken);
    }

    public static async Task<SessionClearResult> ClearSessionAsync(
        HttpClient client,
        string sessionBaseUrl,
        string agentId,
        string userId,
        ChannelKind channel,
        CancellationToken cancellationToken, string? chatSessionId = null)
    {
        using var response = await client.DeleteAsync(
            $"{sessionBaseUrl.TrimEnd('/')}/api/sessions/{Uri.EscapeDataString(agentId)}/messages?userId={Uri.EscapeDataString(userId)}&channel={Uri.EscapeDataString(channel.ToString())}{ChatSessionQuery.For(chatSessionId)}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Session reset failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<SessionClearResult>(CreateSessionJsonOptions(), cancellationToken)
            ?? throw new InvalidOperationException("Session reset response was empty.");
    }
}

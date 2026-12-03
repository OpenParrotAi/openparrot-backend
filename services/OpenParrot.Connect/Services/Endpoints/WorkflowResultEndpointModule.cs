using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>Owner-pinned sharing and deletion APIs for durable workflow results.</summary>
internal sealed class WorkflowResultEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/workflow-results/{planId}/shares", async (HttpContext context, string planId, IHttpClientFactory clients, IConfiguration config, CancellationToken ct)
            => await ForwardSharesAsync(context, planId, clients, config, HttpMethod.Get, null, ct))
            .WithName("ListOwnWorkflowResultShares").WithOpenParrot(m => { m.Summary = "List workflow result shares"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesRead); });

        routes.MapPost("/api/workflow-results/{planId}/shares", async (HttpContext context, string planId, WorkflowShareCreateRequest request, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite);
            if (denied is not null) return denied;
            var owner = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
            if (string.IsNullOrWhiteSpace(owner)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var recipient = await ResolveRecipientAsync(request.RecipientEmail, clients, config, ct);
            if (recipient is null || recipient.Disabled) return Results.NotFound();
            var client = ForwardingHelpers.CreateInternalClient(clients, config);
            using var response = await client.PostAsJsonAsync($"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/{Uri.EscapeDataString(planId)}/shares", new WorkflowResultGrantRequest(owner, recipient.UserId), ct);
            return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
        }).WithName("GrantOwnWorkflowResultShare").WithOpenParrot(m => { m.Summary = "Share workflow result by account email"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapDelete("/api/workflow-results/{planId}/shares/{granteeUserId}", async (HttpContext context, string planId, string granteeUserId, IHttpClientFactory clients, IConfiguration config, CancellationToken ct)
            => await ForwardSharesAsync(context, planId, clients, config, HttpMethod.Delete, granteeUserId, ct))
            .WithName("RevokeOwnWorkflowResultShare").WithOpenParrot(m => { m.Summary = "Revoke workflow result access"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });

        routes.MapDelete("/api/workflow-results/{planId}", async (HttpContext context, string planId, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.WorkspacesWrite);
            if (denied is not null) return denied;
            var owner = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
            if (string.IsNullOrWhiteSpace(owner)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await ForwardingHelpers.ForwardSessionDeleteAsync(clients, config, $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/{Uri.EscapeDataString(planId)}?ownerUserId={Uri.EscapeDataString(owner)}", ct);
        }).WithName("DeleteOwnWorkflowResult").WithOpenParrot(m => { m.Summary = "Delete durable workflow result"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkspacesWrite); });
    }

    private static async Task<IResult> ForwardSharesAsync(HttpContext context, string planId, IHttpClientFactory clients, IConfiguration config, HttpMethod method, string? grantee, CancellationToken ct)
    {
        var scope = method == HttpMethod.Get ? OpenParrotCapabilities.WorkspacesRead : OpenParrotCapabilities.WorkspacesWrite;
        var denied = OpenParrotSecurity.Authorize(context, config, scope);
        if (denied is not null) return denied;
        var owner = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
        if (string.IsNullOrWhiteSpace(owner)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var suffix = method == HttpMethod.Get ? "/shares" : $"/shares/{Uri.EscapeDataString(grantee!)}";
        var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/workflow-results/{Uri.EscapeDataString(planId)}{suffix}?ownerUserId={Uri.EscapeDataString(owner)}";
        return method == HttpMethod.Get
            ? await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<WorkflowShareGrant>>(clients, config, url, ct)
            : await ForwardingHelpers.ForwardSessionDeleteAsync(clients, config, url, ct);
    }

    private static async Task<UserDto?> ResolveRecipientAsync(string email, IHttpClientFactory clients, IConfiguration config, CancellationToken ct)
    {
        var normalized = email.Trim(); if (normalized.Length == 0) return null;
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        using var response = await client.GetAsync($"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users", ct);
        if (!response.IsSuccessStatusCode) return null;
        var users = await response.Content.ReadFromJsonAsync<IReadOnlyList<UserDto>>(
            ForwardingHelpers.CreateSessionJsonOptions(),
            ct) ?? [];
        return users.FirstOrDefault(user => string.Equals(user.Email, normalized, StringComparison.OrdinalIgnoreCase));
    }
}

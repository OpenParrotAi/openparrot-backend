using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>Named-user, run-only sharing controls for reusable workflow definitions.</summary>
internal sealed class WorkflowTemplateShareEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/workflows/{templateId}/shares", async (HttpContext context, string templateId, IHttpClientFactory clients, IConfiguration config, CancellationToken ct)
            => await ForwardAsync(context, templateId, clients, config, HttpMethod.Get, null, ct)).WithName("ListOwnWorkflowTemplateShares").WithOpenParrot(m => { m.Summary = "List workflow template shares"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsShare); });
        routes.MapPost("/api/workflows/{templateId}/shares", async (HttpContext context, string templateId, WorkflowShareCreateRequest request, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var denied = ConnectAuthorizationHelpers.AuthorizePublic(context, config, OpenParrotCapabilities.WorkflowsShare); if (denied is not null) return denied;
            var owner = PrincipalHelpers.ResolveCurrentPrincipalUserId(context); if (string.IsNullOrWhiteSpace(owner)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var recipient = await ResolveRecipientAsync(request.RecipientEmail, clients, config, ct); if (recipient is null || recipient.Disabled) return Results.NotFound();
            var client = ForwardingHelpers.CreateInternalClient(clients, config);
            using var response = await client.PostAsJsonAsync($"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}/shares", new WorkflowTemplateGrantRequest(owner, recipient.UserId), ct);
            return await ForwardingHelpers.ToForwardedResultAsync<object>(response, ct);
        }).WithName("GrantOwnWorkflowTemplateShare").WithOpenParrot(m => { m.Summary = "Share workflow definition by account email"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsShare); });
        routes.MapDelete("/api/workflows/{templateId}/shares/{granteeUserId}", async (HttpContext context, string templateId, string granteeUserId, IHttpClientFactory clients, IConfiguration config, CancellationToken ct)
            => await ForwardAsync(context, templateId, clients, config, HttpMethod.Delete, granteeUserId, ct)).WithName("RevokeOwnWorkflowTemplateShare").WithOpenParrot(m => { m.Summary = "Revoke workflow template access"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsShare); });
    }

    private static async Task<IResult> ForwardAsync(HttpContext context, string templateId, IHttpClientFactory clients, IConfiguration config, HttpMethod method, string? grantee, CancellationToken ct)
    {
        var denied = ConnectAuthorizationHelpers.AuthorizePublic(
            context,
            config,
            OpenParrotCapabilities.WorkflowsShare);
        if (denied is not null) return denied;
        var owner = PrincipalHelpers.ResolveCurrentPrincipalUserId(context); if (string.IsNullOrWhiteSpace(owner)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var suffix = method == HttpMethod.Get ? "/shares" : $"/shares/{Uri.EscapeDataString(grantee!)}";
        var url = $"{UrlHelpers.ResolveRouteBaseUrl(config)}/api/route/plan-templates/{Uri.EscapeDataString(templateId)}{suffix}?ownerUserId={Uri.EscapeDataString(owner)}";
        return method == HttpMethod.Get ? await ForwardingHelpers.ForwardSessionGetAsync<IReadOnlyList<WorkflowShareGrant>>(clients, config, url, ct) : await ForwardingHelpers.ForwardSessionDeleteAsync(clients, config, url, ct);
    }

    private static async Task<UserDto?> ResolveRecipientAsync(string email, IHttpClientFactory clients, IConfiguration config, CancellationToken ct)
    {
        var client = ForwardingHelpers.CreateInternalClient(clients, config);
        using var response = await client.GetAsync($"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users", ct);
        if (!response.IsSuccessStatusCode) return null;
        var users = await response.Content.ReadFromJsonAsync<IReadOnlyList<UserDto>>(
            ForwardingHelpers.CreateSessionJsonOptions(),
            ct) ?? [];
        return users.FirstOrDefault(x => string.Equals(x.Email, email.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

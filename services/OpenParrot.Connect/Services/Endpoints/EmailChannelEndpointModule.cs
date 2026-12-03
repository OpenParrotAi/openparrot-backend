using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>Authorized public email façade. All network operations are brokered by Egress.</summary>
internal sealed class EmailChannelEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/channels/email/outbound", async (
            HttpContext context, EmailOutboundMessage outbound, IConfiguration config,
            EmailDeliveryQueue queue, ConnectIngressRateLimiter limiter, IHttpClientFactory clients,
            CancellationToken cancellationToken) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeEmailOutbound);
            if (denied is not null) return denied;
            if (string.IsNullOrWhiteSpace(outbound.AgentId) || string.IsNullOrWhiteSpace(outbound.AccountId) || outbound.To is null or { Count: 0 })
                return Results.BadRequest("agentId, accountId and at least one recipient are required.");
            var limited = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                context, limiter, clients, config, ConnectIngressRateLimitPolicies.EmailOutboundAccount,
                $"email-outbound:{outbound.AccountId}:{outbound.AgentId}", "account", "email",
                "EmailOutboundRateLimited", outbound.AgentId, outbound.AccountId, cancellationToken);
            if (limited is not null) return limited;
            var deliveryId = Guid.NewGuid().ToString("N");
            try { await queue.QueueAsync(new QueuedEmailDelivery(deliveryId, outbound, DateTimeOffset.UtcNow), cancellationToken); }
            catch (DeliveryQueueFullException) { return DeliveryCapacityHelpers.Rejected(context); }
            return Results.Accepted($"/api/channels/email/outbound/{deliveryId}", new EmailDeliveryResponse(true, deliveryId, "email", null));
        })
        .WithName("SendEmailOutbound")
        .Produces<EmailDeliveryResponse>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m => {
            m.Description = "202 confirms in-memory admission, not delivery. Saturation returns 503 with code delivery_queue_full and Retry-After. No automatic resend; queued deliveries are lost on restart."; m.Summary = "Queue email delivery through Egress"; m.Tags.Add("email"); m.RequiredScopes.Add(OpenParrotSecurity.ScopeEmailOutbound); });

        routes.MapPost("/api/channels/email/test", async (
            HttpContext context, EmailAccountSettingsUpsert request, IConfiguration config,
            EgressChannelClient egress, CancellationToken cancellationToken) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.EmailSettingsWrite);
            return denied ?? Results.Ok(await egress.TestEmailAsync(request, cancellationToken));
        })
        .WithName("TestEmailConnectivity")
        .WithOpenParrot(m => { m.Summary = "Test email settings through Egress"; m.Tags.Add("email"); m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite); });

        routes.MapPost("/api/channels/email/mark", async (
            HttpContext context, EmailMarkRequest request, IConfiguration config,
            EgressChannelClient egress, CancellationToken cancellationToken) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeEmailOutbound);
            if (denied is not null) return denied;
            var result = await egress.MarkEmailAsync(request, cancellationToken);
            return result.Success ? Results.Ok(new { ok = true }) : Results.Problem(result.SafeMessage, statusCode: StatusCodes.Status502BadGateway);
        })
        .WithName("MarkEmailRead")
        .WithOpenParrot(m => { m.Summary = "Update email state through Egress"; m.Tags.Add("email"); m.RequiredScopes.Add(OpenParrotSecurity.ScopeEmailOutbound); });

        routes.MapPost("/api/channels/email/fetch", async (
            HttpContext context, EmailFetchRequest request, IConfiguration config,
            EgressChannelClient egress, AttachmentFileStore files, CancellationToken cancellationToken) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeEmailInbound);
            if (denied is not null) return denied;
            if (string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.AccountId)) return Results.BadRequest("agentId and accountId are required.");
            var fetched = await egress.FetchEmailAsync(request, cancellationToken);
            var output = new List<EmailInboundMessage>(fetched.Messages.Count);
            foreach (var message in fetched.Messages)
            {
                var retained = new List<MessageAttachment>();
                foreach (var attachment in message.Attachments ?? []) retained.Add(await files.PersistAsync(request.AgentId, attachment, cancellationToken, message.From));
                output.Add(message with { Attachments = retained.Count == 0 ? null : retained });
            }
            return Results.Ok(new EmailFetchResult(output));
        })
        .WithName("FetchEmailInbound")
        .WithOpenParrot(m => { m.Summary = "Fetch email through Egress"; m.Tags.Add("email"); m.RequiredScopes.Add(OpenParrotSecurity.ScopeEmailInbound); });
    }
}

using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Ingress rate-limit enforcement + session-reset command detection. Kept
/// static in Phase A. Phase C will fold <c>EnforceHttpIngressRateLimitAsync</c>
/// into the <c>IConnectForwarder</c> service so per-policy limits share a
/// single audit emit path.
/// </summary>
internal static class IngressRateLimitHelpers
{
    public static async Task<IResult?> EnforceHttpIngressRateLimitAsync(
        HttpContext httpContext,
        ConnectIngressRateLimiter ingressRateLimiter,
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string policyName,
        string partitionKey,
        string partitionKind,
        string channel,
        string auditAction,
        string? agentId,
        string? userId,
        CancellationToken cancellationToken)
    {
        var lease = ingressRateLimiter.Acquire(policyName, partitionKey, partitionKind, channel);
        if (lease.IsAllowed)
        {
            return null;
        }

        var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(lease.RetryAfter.TotalSeconds));
        httpContext.Response.Headers["Retry-After"] = retryAfterSeconds.ToString();
        httpContext.Response.Headers["X-OpenParrot-RateLimit-Policy"] = lease.PolicyName;

        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        var sessionBaseUrl = UrlHelpers.ResolveSessionBaseUrl(config);
        await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
            EventId: Guid.NewGuid().ToString("N"),
            Service: "OpenParrot.Connect",
            Scope: "rate-limit:ingress",
            Action: auditAction,
            AgentId: agentId,
            UserId: userId,
            Status: "rate_limited",
            Details: $"policy={lease.PolicyName}; retryAfterSeconds={retryAfterSeconds}; partitionKind={partitionKind}; summary=rate_limited",
            Timestamp: DateTimeOffset.UtcNow), cancellationToken);

        return Results.Json(
            new
            {
                error = "rate_limited",
                policy = lease.PolicyName,
                retryAfterSeconds
            },
            statusCode: StatusCodes.Status429TooManyRequests);
    }
}
